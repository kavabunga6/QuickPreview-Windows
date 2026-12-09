use super::common::*;
use crate::{Result, WorkerError};
use serde::Serialize;
use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom};
use std::path::Path;
use std::time::{Duration, Instant};

const LIMIT: usize = 1000;
#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
struct Entry {
    path: String,
    size: Option<u64>,
    is_directory: bool,
    modified: Option<String>,
    is_encrypted: bool,
}

pub(super) fn read(path: &Path) -> Result<serde_json::Value> {
    let mut file = File::open(path)?;
    if file.metadata()?.len() > 2 * 1024 * 1024 * 1024 {
        return Err(WorkerError::Unsupported(
            "Archive exceeds native metadata budget",
        ));
    }
    let mut signature = [0u8; 8];
    let count = file.read(&mut signature)?;
    file.rewind()?;
    let (entries, truncated) = if (count >= 4 && signature[..2] == *b"PK")
        || matches!(extension(path).as_str(), "zip" | "zipx")
    {
        zip(path)?
    } else if signature[..6] == [0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c] {
        seven(path)?
    } else if count >= 7 && signature[..7] == *b"Rar!\x1a\x07\0" {
        rar4(file)?
    } else if signature == *b"Rar!\x1a\x07\x01\0" {
        rar5(file)?
    } else {
        compressed(path, file)?
    };
    let bytes: u64 = entries
        .iter()
        .filter_map(|e| if e.is_directory { None } else { e.size })
        .fold(0, u64::saturating_add);
    let mut summary = if entries.is_empty() {
        "Архив пуст".to_owned()
    } else {
        format!("Элементов: {} · размер: {} байт", entries.len(), bytes)
    };
    if truncated {
        summary.push_str(" · показана часть архива");
    }
    Ok(
        serde_json::json!({"Entries":entries,"Summary":summary,"IsTruncated":truncated,"Error":null}),
    )
}
fn zip(path: &Path) -> Result<(Vec<Entry>, bool)> {
    let mut archive = zip::ZipArchive::new(File::open(path)?).map_err(|_| invalid())?;
    let truncated = archive.len() > LIMIT;
    let mut result = Vec::new();
    for i in 0..archive.len().min(LIMIT) {
        let file = archive.by_index_raw(i).map_err(|_| invalid())?;
        let modified = file.last_modified().and_then(|d| {
            date(
                d.year() as i32,
                d.month() as u32,
                d.day() as u32,
                d.hour() as u32,
                d.minute() as u32,
                d.second() as u32,
            )
        });
        result.push(Entry {
            path: decode_name(file.name_raw()).replace('\\', "/"),
            size: if file.is_dir() {
                None
            } else {
                Some(file.size())
            },
            is_directory: file.is_dir(),
            modified,
            is_encrypted: file.encrypted(),
        });
    }
    Ok((result, truncated))
}
fn seven(path: &Path) -> Result<(Vec<Entry>, bool)> {
    let archive = sevenz_rust::Archive::open(path)
        .map_err(|_| WorkerError::Unsupported("7z encrypted or unsupported header"))?;
    let truncated = archive.files.len() > LIMIT;
    let result = archive
        .files
        .iter()
        .take(LIMIT)
        .enumerate()
        .map(|(index, file)| {
            let encrypted = archive
                .stream_map
                .file_folder_index
                .get(index)
                .copied()
                .flatten()
                .and_then(|i| archive.folders.get(i))
                .is_some_and(|folder| {
                    folder
                        .coders
                        .iter()
                        .any(|coder| coder.decompression_method_id() == [6, 0xf1, 7, 1])
                });
            Entry {
                path: file.name.replace('\\', "/"),
                size: if file.is_directory {
                    None
                } else {
                    Some(file.size)
                },
                is_directory: file.is_directory,
                modified: if file.has_last_modified_date {
                    unix(file.last_modified_date.to_unix_time())
                } else {
                    None
                },
                is_encrypted: encrypted,
            }
        })
        .collect();
    Ok((result, truncated))
}
fn compressed(path: &Path, file: File) -> Result<(Vec<Entry>, bool)> {
    let ext = extension(path);
    if ext == "tar" {
        return tar_seek(file);
    }
    let reader: Box<dyn Read> = match ext.as_str() {
        "gz" | "gzip" | "tgz" => Box::new(flate2::read::GzDecoder::new(file)),
        "bz2" | "bzip2" | "tbz" | "tbz2" => Box::new(bzip2_rs::DecoderReader::new(file)),
        "xz" | "txz" => Box::new(lzma_rust2::XzReader::new_mem_limit(file, true, 256 * 1024)),
        "zst" | "zstd" | "tzst" => {
            Box::new(ruzstd::decoding::StreamingDecoder::new(file).map_err(|_| invalid())?)
        }
        _ => return Err(WorkerError::Unsupported("Unsupported archive compression")),
    };
    let mut bounded = BudgetReader {
        inner: reader,
        remaining: 128 * 1024 * 1024,
        started: Instant::now(),
    };
    let mut prefix = vec![0u8; 512];
    let mut len = 0;
    while len < prefix.len() {
        let n = bounded.read(&mut prefix[len..])?;
        if n == 0 {
            break;
        }
        len += n;
    }
    prefix.truncate(len);
    if prefix.len() == 512 && prefix.iter().all(|b| *b == 0) {
        return Ok((Vec::new(), false));
    }
    if prefix.len() == 512 && is_tar(&prefix) {
        tar_read(io::Cursor::new(prefix).chain(bounded))
    } else {
        let name = path
            .file_stem()
            .unwrap_or_default()
            .to_string_lossy()
            .to_string();
        Ok((
            vec![Entry {
                path: name,
                size: None,
                is_directory: false,
                modified: None,
                is_encrypted: false,
            }],
            false,
        ))
    }
}
fn tar_seek(file: File) -> Result<(Vec<Entry>, bool)> {
    let mut archive = tar::Archive::new(file);
    let mut result = Vec::new();
    let started = Instant::now();
    let mut truncated = false;
    for item in archive.entries_with_seek().map_err(|_| invalid())? {
        if result.len() == LIMIT || started.elapsed() > Duration::from_secs(8) {
            truncated = true;
            break;
        }
        let entry = item.map_err(|_| invalid())?;
        result.push(tar_entry(&entry)?);
    }
    Ok((result, truncated))
}
fn tar_read(reader: impl Read) -> Result<(Vec<Entry>, bool)> {
    let mut archive = tar::Archive::new(reader);
    let mut result = Vec::new();
    let mut truncated = false;
    for item in archive.entries().map_err(|_| invalid())? {
        if result.len() == LIMIT {
            truncated = true;
            break;
        }
        match item {
            Ok(entry) => result.push(tar_entry(&entry)?),
            Err(error) if error.kind() == io::ErrorKind::Other => {
                truncated = true;
                break;
            }
            Err(_) => return Err(invalid()),
        }
    }
    Ok((result, truncated))
}
fn tar_entry<R: Read>(entry: &tar::Entry<'_, R>) -> Result<Entry> {
    let is_directory = entry.header().entry_type().is_dir();
    Ok(Entry {
        path: entry
            .path()
            .map_err(|_| invalid())?
            .to_string_lossy()
            .replace('\\', "/"),
        size: if is_directory {
            None
        } else {
            Some(entry.size())
        },
        is_directory,
        modified: entry
            .header()
            .mtime()
            .ok()
            .and_then(|s| i64::try_from(s).ok())
            .and_then(unix),
        is_encrypted: false,
    })
}
fn is_tar(bytes: &[u8]) -> bool {
    let expected = std::str::from_utf8(&bytes[148..156])
        .ok()
        .and_then(|s| u64::from_str_radix(s.trim_matches(['\0', ' ']), 8).ok());
    let sum: u64 = bytes
        .iter()
        .enumerate()
        .map(|(i, b)| {
            if (148..156).contains(&i) {
                32
            } else {
                *b as u64
            }
        })
        .sum();
    expected == Some(sum)
}
struct BudgetReader<R> {
    inner: R,
    remaining: u64,
    started: Instant,
}
impl<R: Read> Read for BudgetReader<R> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        if self.remaining == 0 || self.started.elapsed() > Duration::from_secs(8) {
            return Err(io::Error::other("archive listing budget"));
        }
        let length = buffer.len().min(self.remaining as usize);
        let n = self.inner.read(&mut buffer[..length])?;
        self.remaining -= n as u64;
        Ok(n)
    }
}
fn date(y: i32, m: u32, d: u32, h: u32, minute: u32, s: u32) -> Option<String> {
    chrono::NaiveDate::from_ymd_opt(y, m, d)?
        .and_hms_opt(h, minute, s)
        .map(|d| d.format("%Y-%m-%dT%H:%M:%S").to_string())
}
fn unix(seconds: i64) -> Option<String> {
    chrono::DateTime::from_timestamp(seconds, 0).map(|d| d.format("%Y-%m-%dT%H:%M:%SZ").to_string())
}
fn dos_time(value: u32) -> Option<String> {
    date(
        1980 + ((value >> 25) & 127) as i32,
        (value >> 21) & 15,
        (value >> 16) & 31,
        (value >> 11) & 31,
        (value >> 5) & 63,
        (value & 31) * 2,
    )
}
fn decode_name(bytes: &[u8]) -> String {
    std::str::from_utf8(bytes)
        .map(str::to_owned)
        .unwrap_or_else(|_| encoding_rs::IBM866.decode(bytes).0.into_owned())
}
fn le16(bytes: &[u8], at: usize) -> Result<u16> {
    let p = bytes.get(at..at + 2).ok_or_else(invalid)?;
    Ok(u16::from_le_bytes([p[0], p[1]]))
}
fn le32(bytes: &[u8], at: usize) -> Result<u32> {
    let p = bytes.get(at..at + 4).ok_or_else(invalid)?;
    Ok(u32::from_le_bytes([p[0], p[1], p[2], p[3]]))
}

fn rar4(mut file: File) -> Result<(Vec<Entry>, bool)> {
    let length = file.metadata()?.len();
    file.seek(SeekFrom::Start(7))?;
    let mut result = Vec::new();
    let started = Instant::now();
    while file.stream_position()? < length {
        if result.len() == LIMIT || started.elapsed() > Duration::from_secs(8) {
            return Ok((result, true));
        }
        let start = file.stream_position()?;
        let mut base = [0; 7];
        file.read_exact(&mut base)?;
        let kind = base[2];
        let flags = le16(&base, 3)?;
        let size = le16(&base, 5)? as usize;
        if size < 7 || start + size as u64 > length {
            return Err(invalid());
        }
        let mut header = base.to_vec();
        header.resize(size, 0);
        file.read_exact(&mut header[7..])?;
        if kind == 0x73 && flags & 0x80 != 0 {
            return Err(WorkerError::Unsupported("RAR headers are encrypted"));
        }
        let mut packed = if flags & 0x8000 != 0 {
            le32(&header, 7)? as u64
        } else {
            0
        };
        if kind == 0x74 {
            if header.len() < 32 {
                return Err(invalid());
            }
            let mut unpacked = le32(&header, 11)? as u64;
            let name_len = le16(&header, 26)? as usize;
            let mut offset = 32;
            if flags & 0x100 != 0 {
                packed |= (le32(&header, 32)? as u64) << 32;
                unpacked |= (le32(&header, 36)? as u64) << 32;
                offset = 40;
            }
            let raw = header.get(offset..offset + name_len).ok_or_else(invalid)?;
            let name = if flags & 0x200 != 0 {
                rar_unicode(raw)
            } else {
                decode_name(raw)
            };
            let directory = flags & 0xe0 == 0xe0 || le32(&header, 28)? & 0x10 != 0;
            result.push(Entry {
                path: name.replace('\\', "/"),
                size: if directory { None } else { Some(unpacked) },
                is_directory: directory,
                modified: dos_time(le32(&header, 20)?),
                is_encrypted: flags & 4 != 0,
            });
        }
        let next = start
            .checked_add(size as u64)
            .and_then(|n| n.checked_add(packed))
            .ok_or_else(invalid)?;
        if next > length {
            return Err(invalid());
        }
        file.seek(SeekFrom::Start(next))?;
        if kind == 0x7b {
            break;
        }
    }
    Ok((result, false))
}
fn rar_unicode(raw: &[u8]) -> String {
    let Some(zero) = raw.iter().position(|b| *b == 0) else {
        return decode_name(raw);
    };
    let ansi = &raw[..zero];
    let data = &raw[zero + 1..];
    if data.is_empty() {
        return decode_name(ansi);
    }
    let high = (data[0] as u16) << 8;
    let mut at = 1;
    let mut flags = 0u8;
    let mut bits = 0;
    let mut output = Vec::new();
    while at < data.len() && output.len() < 4096 {
        if bits == 0 {
            flags = data[at];
            at += 1;
            bits = 8;
        }
        let mode = flags >> 6;
        flags <<= 2;
        bits -= 2;
        match mode {
            0 | 1 => {
                if let Some(b) = data.get(at) {
                    output.push(if mode == 1 {
                        high | *b as u16
                    } else {
                        *b as u16
                    });
                    at += 1;
                } else {
                    break;
                }
            }
            2 => {
                if at + 1 >= data.len() {
                    break;
                }
                output.push(u16::from_le_bytes([data[at], data[at + 1]]));
                at += 2;
            }
            _ => {
                let Some(length) = data.get(at).copied() else {
                    break;
                };
                at += 1;
                let correction = if length & 128 != 0 {
                    let Some(c) = data.get(at).copied() else {
                        break;
                    };
                    at += 1;
                    Some(c)
                } else {
                    None
                };
                for _ in 0..(length & 127) as usize + 2 {
                    let Some(b) = ansi.get(output.len()) else {
                        break;
                    };
                    output.push(match correction {
                        Some(c) => high | b.wrapping_add(c) as u16,
                        None => *b as u16,
                    });
                }
            }
        }
    }
    String::from_utf16_lossy(&output)
}
fn varint(bytes: &[u8], at: &mut usize) -> Result<u64> {
    let mut value = 0u64;
    for shift in (0..=63).step_by(7) {
        let b = *bytes.get(*at).ok_or_else(invalid)?;
        *at += 1;
        if shift == 63 && b > 1 {
            return Err(invalid());
        }
        value |= ((b & 127) as u64) << shift;
        if b & 128 == 0 {
            return Ok(value);
        }
    }
    Err(invalid())
}
fn read_varint(file: &mut File) -> Result<u64> {
    let mut bytes = Vec::new();
    for _ in 0..10 {
        let mut b = [0];
        file.read_exact(&mut b)?;
        bytes.push(b[0]);
        if b[0] & 128 == 0 {
            return varint(&bytes, &mut 0);
        }
    }
    Err(invalid())
}
fn rar5(mut file: File) -> Result<(Vec<Entry>, bool)> {
    let length = file.metadata()?.len();
    file.seek(SeekFrom::Start(8))?;
    let mut result = Vec::new();
    let started = Instant::now();
    while file.stream_position()? < length {
        if result.len() == LIMIT || started.elapsed() > Duration::from_secs(8) {
            return Ok((result, true));
        }
        let mut crc = [0; 4];
        file.read_exact(&mut crc)?;
        let size = read_varint(&mut file)?;
        if size > 2 * 1024 * 1024 || size > length - file.stream_position()? {
            return Err(invalid());
        }
        let mut header = vec![0; size as usize];
        file.read_exact(&mut header)?;
        let mut at = 0;
        let kind = varint(&header, &mut at)?;
        let flags = varint(&header, &mut at)?;
        let extra = if flags & 1 != 0 {
            varint(&header, &mut at)? as usize
        } else {
            0
        };
        let packed = if flags & 2 != 0 {
            varint(&header, &mut at)?
        } else {
            0
        };
        if kind == 4 {
            return Err(WorkerError::Unsupported("RAR headers are encrypted"));
        }
        if kind == 2 {
            let file_flags = varint(&header, &mut at)?;
            let size = varint(&header, &mut at)?;
            let _attributes = varint(&header, &mut at)?;
            let modified = if file_flags & 2 != 0 {
                let seconds = le32(&header, at)?;
                at += 4;
                unix(seconds as i64)
            } else {
                None
            };
            if file_flags & 4 != 0 {
                at = at.checked_add(4).ok_or_else(invalid)?;
            }
            let _compression = varint(&header, &mut at)?;
            let _os = varint(&header, &mut at)?;
            let name_size = varint(&header, &mut at)? as usize;
            let name = std::str::from_utf8(header.get(at..at + name_size).ok_or_else(invalid)?)
                .map_err(|_| invalid())?
                .replace('\\', "/");
            at += name_size;
            let mut encrypted = false;
            let extra_end = at.checked_add(extra).ok_or_else(invalid)?.min(header.len());
            while at < extra_end {
                let field = varint(&header, &mut at)? as usize;
                let end = at.checked_add(field).ok_or_else(invalid)?;
                if end > extra_end {
                    return Err(invalid());
                }
                let record = varint(&header, &mut at)?;
                if record == 1 {
                    encrypted = true;
                }
                at = end;
            }
            result.push(Entry {
                path: name,
                size: if file_flags & 9 != 0 {
                    None
                } else {
                    Some(size)
                },
                is_directory: file_flags & 1 != 0,
                modified,
                is_encrypted: encrypted,
            });
        }
        let next = file
            .stream_position()?
            .checked_add(packed)
            .ok_or_else(invalid)?;
        if next > length {
            return Err(invalid());
        }
        file.seek(SeekFrom::Start(next))?;
        if kind == 5 {
            break;
        }
    }
    Ok((result, false))
}
