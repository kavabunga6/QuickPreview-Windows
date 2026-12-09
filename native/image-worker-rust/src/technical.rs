//! Read-only inspection of local technical data. Selected binaries are never loaded/executed.
use crate::{Result, WorkerError};
use std::ffi::{c_char, c_int, c_void, CStr, CString};
use std::fmt::Write as FmtWrite;
use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom};
use std::net::{Ipv4Addr, Ipv6Addr};
use std::os::windows::ffi::OsStrExt;
use std::path::Path;
use std::ptr;
use std::time::{Duration, Instant};

const MAX_PACKETS: usize = 128;
const MAX_TEXT: usize = 256 * 1024;
const CERT_EXTENSIONS: &[&str] = &["cer", "crt", "der", "pem", "pfx", "p12", "p7b", "p7c"];

struct Preview {
    text: String,
    summary: String,
    truncated: bool,
}
impl Preview {
    fn new(text: String, summary: impl Into<String>, truncated: bool) -> Self {
        Self {
            text,
            summary: summary.into(),
            truncated,
        }
    }
}

pub(crate) fn render(kind: &str, path: &Path, out: &Path) -> Result<String> {
    if kind != "technical" {
        return Err(WorkerError::Unsupported(
            "Этот обработчик ожидает технический файл.",
        ));
    }
    let mut input = File::open(path)?;
    let length = input.metadata()?.len();
    let prefix = read_at(&mut input, 0, length.min(32) as usize)?;
    let extension = path
        .extension()
        .and_then(|value| value.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase();
    let certificate = CERT_EXTENSIONS.contains(&extension.as_str());
    let result = if prefix.starts_with(b"SQLite format 3\0") {
        sqlite(path, &prefix)
    } else if extension == "evtx" {
        events(path)
    } else if matches!(extension.as_str(), "pcap" | "pcapng" | "cap")
        || is_pcap(&prefix)
        || prefix.starts_with(&[10, 13, 13, 10])
    {
        if prefix.starts_with(&[10, 13, 13, 10]) {
            pcapng(&mut input, length)
        } else {
            pcap(&mut input, length)
        }
    } else if prefix.starts_with(b"MZ") {
        pe(path, &mut input, length)
    } else if certificate {
        certificates(path, &mut input, length)
    } else if matches!(extension.as_str(), "iso" | "img") {
        iso(&mut input, length)
    } else {
        hex(&mut input, length, None)
    };
    let mut preview = match result {
        Ok(value) => value,
        Err(error @ WorkerError::Unsupported(_)) => return Err(error),
        Err(_) if certificate => Preview::new(
            "Не удалось прочитать открытые метаданные сертификата.\n\nЗакрытые ключи и содержимое контейнера не показываются.".to_owned(),
            "X.509 • метаданные недоступны", false),
        Err(_) => hex(&mut input, length, Some("Не удалось разобрать формат; показан ограниченный hex-просмотр."))?,
    };
    if preview.text.len() > MAX_TEXT {
        preview.text = clip(&preview.text, MAX_TEXT / 2);
        preview.text.push_str("\n… предпросмотр ограничен");
        preview.truncated = true;
    }
    let summary = preview.summary.clone();
    let payload = serde_json::json!({"Text": preview.text, "Summary": preview.summary, "IsTruncated": preview.truncated});
    serde_json::to_writer(File::create(out.join("payload.json"))?, &payload)
        .map_err(io::Error::other)?;
    Ok(summary)
}

fn invalid() -> WorkerError {
    WorkerError::Invalid("Данные технического файла повреждены.")
}
fn clip(value: &str, count: usize) -> String {
    let mut result: String = value.chars().take(count).collect();
    if value.chars().count() > count {
        result.push('…');
    }
    result
}
fn line(value: &str, count: usize) -> String {
    clip(value, count).replace('\r', "\\r").replace('\n', "\\n")
}
fn read_at(input: &mut File, offset: u64, count: usize) -> Result<Vec<u8>> {
    input.seek(SeekFrom::Start(offset))?;
    let mut bytes = vec![0_u8; count];
    input.read_exact(&mut bytes)?;
    Ok(bytes)
}
fn u16_at(bytes: &[u8], offset: usize, big: bool) -> Result<u16> {
    let value: [u8; 2] = bytes
        .get(offset..offset + 2)
        .ok_or_else(invalid)?
        .try_into()
        .map_err(|_| invalid())?;
    Ok(if big {
        u16::from_be_bytes(value)
    } else {
        u16::from_le_bytes(value)
    })
}
fn u32_at(bytes: &[u8], offset: usize, big: bool) -> Result<u32> {
    let value: [u8; 4] = bytes
        .get(offset..offset + 4)
        .ok_or_else(invalid)?
        .try_into()
        .map_err(|_| invalid())?;
    Ok(if big {
        u32::from_be_bytes(value)
    } else {
        u32::from_le_bytes(value)
    })
}
fn u64_at(bytes: &[u8], offset: usize, big: bool) -> Result<u64> {
    let value: [u8; 8] = bytes
        .get(offset..offset + 8)
        .ok_or_else(invalid)?
        .try_into()
        .map_err(|_| invalid())?;
    Ok(if big {
        u64::from_be_bytes(value)
    } else {
        u64::from_le_bytes(value)
    })
}

fn hex(input: &mut File, length: u64, warning: Option<&str>) -> Result<Preview> {
    let bytes = read_at(input, 0, length.min(4096) as usize)?;
    let mut text = String::new();
    if let Some(warning) = warning {
        let _ = writeln!(text, "{warning}\n");
    }
    if bytes.is_empty() {
        text.push_str("Файл пуст.\n");
    }
    for (index, row) in bytes.chunks(16).enumerate() {
        let _ = write!(text, "{:08X}  ", index * 16);
        for column in 0..16 {
            if let Some(value) = row.get(column) {
                let _ = write!(text, "{value:02X} ");
            } else {
                text.push_str("   ");
            }
        }
        text.push(' ');
        for &value in row {
            text.push(if (32..=126).contains(&value) {
                value as char
            } else {
                '.'
            });
        }
        text.push('\n');
    }
    let truncated = length > 4096;
    if truncated {
        text.push_str("\n… показаны первые 4096 байт\n");
    }
    Ok(Preview::new(
        text,
        "Hex • ограниченный просмотр байтов",
        truncated,
    ))
}

fn is_pcap(bytes: &[u8]) -> bool {
    bytes.get(..4).is_some_and(|value| {
        matches!(
            value,
            [0xD4, 0xC3, 0xB2, 0xA1]
                | [0xA1, 0xB2, 0xC3, 0xD4]
                | [0x4D, 0x3C, 0xB2, 0xA1]
                | [0xA1, 0xB2, 0x3C, 0x4D]
        )
    })
}
fn link_name(link: u32) -> String {
    match link {
        1 => "Ethernet".to_owned(),
        101 | 228 | 229 => "Raw IP".to_owned(),
        _ => format!("LinkType {link}"),
    }
}
fn protocol(protocol: u8) -> String {
    match protocol {
        1 => "ICMP".to_owned(),
        6 => "TCP".to_owned(),
        17 => "UDP".to_owned(),
        58 => "ICMPv6".to_owned(),
        _ => format!("IP protocol {protocol}"),
    }
}
fn packet_description(packet: &[u8], link: u32) -> Result<String> {
    let (mut offset, mut ether) = if link == 1 && packet.len() >= 14 {
        (14, u16_at(packet, 12, true)?)
    } else if matches!(link, 101 | 228 | 229) {
        (
            0,
            if packet.first().is_some_and(|value| value >> 4 == 6) {
                0x86DD
            } else {
                0x0800
            },
        )
    } else {
        return Ok(link_name(link));
    };
    if matches!(ether, 0x8100 | 0x88A8) && packet.len() >= 18 {
        ether = u16_at(packet, 16, true)?;
        offset = 18;
    }
    if ether == 0x0806 {
        return Ok("ARP".to_owned());
    }
    if ether == 0x0800 && packet.len() >= offset + 20 && packet[offset] >> 4 == 4 {
        let header = ((packet[offset] & 15) as usize) * 4;
        if header < 20 || packet.len() < offset + header {
            return Ok("IPv4 (неполный заголовок)".to_owned());
        }
        let source = Ipv4Addr::new(
            packet[offset + 12],
            packet[offset + 13],
            packet[offset + 14],
            packet[offset + 15],
        );
        let dest = Ipv4Addr::new(
            packet[offset + 16],
            packet[offset + 17],
            packet[offset + 18],
            packet[offset + 19],
        );
        let proto = packet[offset + 9];
        let transport = offset + header;
        if u16_at(packet, offset + 6, true)? & 0x1FFF == 0
            && matches!(proto, 6 | 17)
            && packet.len() >= transport + 4
        {
            return Ok(format!(
                "{} {source}:{} → {dest}:{}",
                protocol(proto),
                u16_at(packet, transport, true)?,
                u16_at(packet, transport + 2, true)?
            ));
        }
        return Ok(format!("{} {source} → {dest}", protocol(proto)));
    }
    if ether == 0x86DD && packet.len() >= offset + 40 {
        let source: [u8; 16] = packet[offset + 8..offset + 24]
            .try_into()
            .map_err(|_| invalid())?;
        let dest: [u8; 16] = packet[offset + 24..offset + 40]
            .try_into()
            .map_err(|_| invalid())?;
        return Ok(format!(
            "{} IPv6 {} → {}",
            protocol(packet[offset + 6]),
            Ipv6Addr::from(source),
            Ipv6Addr::from(dest)
        ));
    }
    Ok(format!("Ethernet type 0x{ether:04X}"))
}
fn timestamp(seconds: f64) -> String {
    if !seconds.is_finite() || !(0.0..=253_402_300_799.0).contains(&seconds) {
        return "время недоступно".to_owned();
    }
    let whole = seconds.floor() as i64;
    let nanos = ((seconds - whole as f64) * 1_000_000_000.0).clamp(0.0, 999_999_999.0) as u32;
    chrono::DateTime::<chrono::Utc>::from_timestamp(whole, nanos)
        .map(|value| value.format("%Y-%m-%d %H:%M:%S%.6f UTC").to_string())
        .unwrap_or_else(|| "время недоступно".to_owned())
}

fn pcap(input: &mut File, length: u64) -> Result<Preview> {
    let header = read_at(input, 0, 24)?;
    if !is_pcap(&header) {
        return Err(invalid());
    }
    let big = matches!(
        header[..4],
        [0xA1, 0xB2, 0xC3, 0xD4] | [0xA1, 0xB2, 0x3C, 0x4D]
    );
    let nanos = matches!(
        header[..4],
        [0x4D, 0x3C, 0xB2, 0xA1] | [0xA1, 0xB2, 0x3C, 0x4D]
    );
    let link = u32_at(&header, 20, big)? & 0xFFFF;
    let mut text = format!(
        "Захват PCAP {}.{}\nКанал: {}  •  SnapLen: {}\n\n",
        u16_at(&header, 4, big)?,
        u16_at(&header, 6, big)?,
        link_name(link),
        u32_at(&header, 16, big)?
    );
    let (mut position, mut count) = (24_u64, 0);
    while position < length && count < MAX_PACKETS {
        let packet = read_at(input, position, 16)?;
        position += 16;
        let captured = u32_at(&packet, 8, big)? as u64;
        if captured > 16 * 1024 * 1024 || captured > length.saturating_sub(position) {
            return Err(invalid());
        }
        let bytes = read_at(input, position, captured.min(128) as usize)?;
        let time = u32_at(&packet, 0, big)? as f64
            + u32_at(&packet, 4, big)? as f64 / if nanos { 1e9 } else { 1e6 };
        count += 1;
        let _ = writeln!(
            text,
            "{count:4}  {}  {captured}/{} байт  {}",
            timestamp(time),
            u32_at(&packet, 12, big)?,
            packet_description(&bytes, link)?
        );
        position += captured;
    }
    let truncated = position < length;
    if count == 0 {
        text.push_str("Пакетов нет.\n");
    }
    if truncated {
        text.push_str("\n… показаны первые 128 пакетов");
    }
    Ok(Preview::new(
        text,
        format!("PCAP • {count} пакетов • без сетевых запросов"),
        truncated,
    ))
}

#[derive(Clone, Copy)]
struct CaptureInterface {
    link: u32,
    resolution: f64,
    offset: i64,
}
fn pcapng(input: &mut File, length: u64) -> Result<Preview> {
    let (mut position, mut count, mut blocks, mut big) = (0_u64, 0, 0, false);
    let mut interfaces: Vec<CaptureInterface> = Vec::new();
    let mut text = "Захват PCAPNG\n\n".to_owned();
    while position < length && count < MAX_PACKETS && blocks < 2048 {
        blocks += 1;
        let header = read_at(input, position, 12)?;
        let section = header[..4] == [10, 13, 13, 10];
        if section {
            big = match &header[8..12] {
                [0x1A, 0x2B, 0x3C, 0x4D] => true,
                [0x4D, 0x3C, 0x2B, 0x1A] => false,
                _ => return Err(invalid()),
            };
            interfaces.clear();
        }
        let block_type = u32_at(&header, 0, big)?;
        let size = u32_at(&header, 4, big)? as u64;
        if size < 12 || !size.is_multiple_of(4) || size > length.saturating_sub(position) {
            return Err(invalid());
        }
        let payload = read_at(input, position + 8, (size - 12).min(16 * 1024) as usize)?;
        if u32_at(&read_at(input, position + size - 4, 4)?, 0, big)? as u64 != size {
            return Err(invalid());
        }
        if section {
            if size < 28 {
                return Err(invalid());
            }
            let _ = writeln!(
                text,
                "Секция {}.{}",
                u16_at(&payload, 4, big)?,
                u16_at(&payload, 6, big)?
            );
        } else if block_type == 1 {
            if payload.len() < 8 || interfaces.len() >= 256 {
                return Err(invalid());
            }
            let mut interface = CaptureInterface {
                link: u16_at(&payload, 0, big)? as u32,
                resolution: 1e6,
                offset: 0,
            };
            let mut offset = 8;
            while offset + 4 <= payload.len() {
                let option = u16_at(&payload, offset, big)?;
                let size = u16_at(&payload, offset + 2, big)? as usize;
                offset += 4;
                if option == 0 || size > payload.len().saturating_sub(offset) {
                    break;
                }
                if option == 9 && size == 1 {
                    let value = payload[offset];
                    interface.resolution = if value & 0x80 == 0 {
                        10_f64.powi(value as i32)
                    } else {
                        2_f64.powi((value & 0x7F) as i32)
                    };
                }
                if option == 14 && size == 8 {
                    interface.offset = u64_at(&payload, offset, big)? as i64;
                }
                offset += (size + 3) & !3;
            }
            let _ = writeln!(
                text,
                "Интерфейс {}: {}  •  SnapLen: {}",
                interfaces.len(),
                link_name(interface.link),
                u32_at(&payload, 4, big)?
            );
            interfaces.push(interface);
        } else if block_type == 6 {
            if payload.len() < 20 || size < 32 {
                return Err(invalid());
            }
            let index = u32_at(&payload, 0, big)? as usize;
            let interface = *interfaces.get(index).ok_or_else(invalid)?;
            let captured = u32_at(&payload, 12, big)?;
            if captured as u64 > size - 32 {
                return Err(invalid());
            }
            let stamp = (u32_at(&payload, 4, big)? as u64) << 32 | u32_at(&payload, 8, big)? as u64;
            let available = (captured as usize).min(128).min(payload.len() - 20);
            count += 1;
            let _ = writeln!(
                text,
                "{count:4}  {}  {captured}/{} байт  {}",
                timestamp(stamp as f64 / interface.resolution + interface.offset as f64),
                u32_at(&payload, 16, big)?,
                packet_description(&payload[20..20 + available], interface.link)?
            );
        } else if block_type == 3 {
            if payload.len() < 4 || interfaces.is_empty() || size < 16 {
                return Err(invalid());
            }
            let original = u32_at(&payload, 0, big)?;
            let captured = (original as u64).min(size - 16);
            let available = (captured as usize).min(128).min(payload.len() - 4);
            count += 1;
            let _ = writeln!(
                text,
                "{count:4}  без отметки времени  {captured}/{original} байт  {}",
                packet_description(&payload[4..4 + available], interfaces[0].link)?
            );
        }
        position += size;
    }
    let truncated = position < length;
    if count == 0 {
        text.push_str("\nПакетов в прочитанных блоках нет.\n");
    }
    if truncated {
        text.push_str("\n… предпросмотр ограничен первыми 128 пакетами / 2048 блоками");
    }
    Ok(Preview::new(
        text,
        format!("PCAPNG • {count} пакетов • без сетевых запросов"),
        truncated,
    ))
}

fn pe(path: &Path, input: &mut File, length: u64) -> Result<Preview> {
    if length > 128 * 1024 * 1024 {
        return Err(WorkerError::Unsupported(
            "PE больше 128 МиБ требует потокового обработчика C#.",
        ));
    }
    let bytes = read_at(input, 0, length as usize)?;
    let offset = u32_at(&bytes, 0x3C, false)? as usize;
    if offset > 16 * 1024 * 1024
        || offset
            .checked_add(24)
            .is_none_or(|value| value > bytes.len())
        || bytes.get(offset..offset + 4) != Some(b"PE\0\0")
    {
        return Err(invalid());
    }
    if u16_at(&bytes, offset + 6, false)? > 96 || u16_at(&bytes, offset + 20, false)? > 4096 {
        return Err(invalid());
    }
    let mut options = goblin::pe::options::ParseOptions::default()
        .with_parse_imports(false)
        .with_parse_resources(false)
        .with_parse_tls_data(false);
    options.parse_attribute_certificates = false;
    let image = goblin::pe::PE::parse_with_opts(&bytes, &options).map_err(|_| invalid())?;
    let architecture = match image.header.coff_header.machine {
        0x14C => "x86",
        0x8664 => "x64",
        0xAA64 => "ARM64",
        0x1C4 => "ARM",
        _ => "неизвестная",
    };
    let mut text = format!("Исполняемый образ PE — анализ без запуска\n\nАрхитектура: {architecture}  •  {}\nТип: {}\nEntry point RVA: 0x{:08X}\nОтметка сборки COFF: 0x{:08X}\n",if image.is_64 {"PE32+"} else {"PE32"},if image.is_lib {"DLL"} else {"приложение / драйвер"},image.entry,image.header.coff_header.time_date_stamp);
    if let Some(optional) = image.header.optional_header {
        let _ = writeln!(
            text,
            "Subsystem: {}  •  Image size: {} байт",
            optional.windows_fields.subsystem, optional.windows_fields.size_of_image
        );
    }
    for (name, value) in pe_versions(path) {
        let _ = writeln!(text, "{name}: {value}");
    }
    text.push_str("\nСекции\nИмя       RVA         В файле     Размер      Флаги\n");
    for section in image.sections.iter().take(96) {
        let name = line(section.name().unwrap_or("?"), 100);
        let _ = writeln!(
            text,
            "{name:8}  {:08X}    {:08X}    {:10}  0x{:08X}",
            section.virtual_address,
            section.pointer_to_raw_data,
            section.size_of_raw_data,
            section.characteristics
        );
    }
    // Enumerate only import descriptors/names, without parsing unbounded symbol lists.
    let directory = if image.is_64 { 112 } else { 96 };
    let optional = offset + 24;
    let optional_size = u16_at(&bytes, offset + 20, false)? as usize;
    let mut truncated = false;
    if optional_size >= directory + 16 {
        let rva = u32_at(&bytes, optional + directory + 8, false)?;
        let size = u32_at(&bytes, optional + directory + 12, false)?;
        let to_offset = |rva: u32| -> Option<usize> {
            image.sections.iter().find_map(|section| {
                let start = section.virtual_address as u64;
                let relative = (rva as u64).checked_sub(start)?;
                if relative >= section.virtual_size.max(section.size_of_raw_data) as u64
                    || relative >= section.size_of_raw_data as u64
                {
                    return None;
                }
                let offset = section.pointer_to_raw_data as u64 + relative;
                if offset < bytes.len() as u64 {
                    Some(offset as usize)
                } else {
                    None
                }
            })
        };
        if rva != 0 {
            if let Some(import) = to_offset(rva) {
                text.push_str("\nИмпортируемые библиотеки (имена; библиотеки не загружаются)\n");
                for index in 0..(size / 20).min(128) as usize {
                    let descriptor = bytes
                        .get(import + index * 20..import + index * 20 + 20)
                        .ok_or_else(invalid)?;
                    if descriptor.iter().all(|&value| value == 0) {
                        break;
                    }
                    let Some(name) = to_offset(u32_at(descriptor, 12, false)?) else {
                        break;
                    };
                    let data = &bytes[name..(name + 260).min(bytes.len())];
                    let end = data
                        .iter()
                        .position(|&value| value == 0)
                        .unwrap_or(data.len());
                    let _ = writeln!(
                        text,
                        "{}",
                        line(&String::from_utf8_lossy(&data[..end]), 260)
                    );
                }
                truncated = size / 20 > 128;
            }
        }
    }
    Ok(Preview::new(
        text,
        "PE • архитектура, версии, секции и зависимости • без запуска",
        truncated,
    ))
}

fn pe_versions(path: &Path) -> Vec<(&'static str, String)> {
    use windows::core::{w, PCSTR};
    use windows::Win32::System::LibraryLoader::{
        GetProcAddress, LoadLibraryExW, LOAD_LIBRARY_SEARCH_SYSTEM32,
    };
    let Ok(module) =
        (unsafe { LoadLibraryExW(w!("version.dll"), None, LOAD_LIBRARY_SEARCH_SYSTEM32) })
    else {
        return Vec::new();
    };
    let library = SystemLibrary(module);
    type GetSize = unsafe extern "system" fn(*const u16, *mut u32) -> u32;
    type GetInfo = unsafe extern "system" fn(*const u16, u32, u32, *mut c_void) -> i32;
    type Query =
        unsafe extern "system" fn(*const c_void, *const u16, *mut *mut c_void, *mut u32) -> i32;
    macro_rules! proc {
        ($name:literal,$ty:ty) => {{
            let Some(address) =
                (unsafe { GetProcAddress(library.0, PCSTR(concat!($name, "\0").as_ptr())) })
            else {
                return Vec::new();
            };
            unsafe { std::mem::transmute::<unsafe extern "system" fn() -> isize, $ty>(address) }
        }};
    }
    let get_size = proc!("GetFileVersionInfoSizeW", GetSize);
    let get_info = proc!("GetFileVersionInfoW", GetInfo);
    let query = proc!("VerQueryValueW", Query);
    let filename: Vec<u16> = path.as_os_str().encode_wide().chain(Some(0)).collect();
    let mut ignored = 0_u32;
    let size = unsafe { get_size(filename.as_ptr(), &mut ignored) };
    if size == 0 || size > 4 * 1024 * 1024 {
        return Vec::new();
    }
    let mut buffer = vec![0_u8; size as usize];
    if unsafe { get_info(filename.as_ptr(), 0, size, buffer.as_mut_ptr().cast()) } == 0 {
        return Vec::new();
    }
    let lookup = |key: &str| -> Option<(*mut c_void, u32)> {
        let wide: Vec<u16> = key.encode_utf16().chain(Some(0)).collect();
        let (mut pointer, mut length) = (ptr::null_mut(), 0_u32);
        if unsafe {
            query(
                buffer.as_ptr().cast(),
                wide.as_ptr(),
                &mut pointer,
                &mut length,
            )
        } == 0
            || pointer.is_null()
        {
            None
        } else {
            Some((pointer, length))
        }
    };
    let within = |pointer: *mut c_void, length: usize| {
        let start = buffer.as_ptr() as usize;
        let address = pointer as usize;
        address >= start
            && address
                .checked_add(length)
                .is_some_and(|end| end <= start + buffer.len())
    };
    let (mut language, mut codepage) = (0x409_u16, 0x4B0_u16);
    if let Some((pointer, length)) = lookup("\\VarFileInfo\\Translation") {
        if length >= 4 && within(pointer, 4) {
            let pair = unsafe { std::slice::from_raw_parts(pointer.cast::<u8>(), 4) };
            language = u16::from_le_bytes([pair[0], pair[1]]);
            codepage = u16::from_le_bytes([pair[2], pair[3]]);
        }
    }
    let mut fields = Vec::new();
    for (key, label) in [
        ("FileDescription", "Описание"),
        ("CompanyName", "Компания"),
        ("FileVersion", "Версия"),
    ] {
        if let Some((pointer, length)) = lookup(&format!(
            "\\StringFileInfo\\{language:04x}{codepage:04x}\\{key}"
        )) {
            let length = length as usize;
            if length > 0
                && length <= 4096
                && (pointer as usize).is_multiple_of(2)
                && within(pointer, length * 2)
            {
                // Native version APIs return a UTF-16 string within this owned buffer.
                let words = unsafe { std::slice::from_raw_parts(pointer.cast::<u16>(), length) };
                let end = words
                    .iter()
                    .position(|&value| value == 0)
                    .unwrap_or(words.len());
                let value = line(&String::from_utf16_lossy(&words[..end]), 500);
                if !value.is_empty() {
                    fields.push((label, value));
                }
            }
        }
    }
    fields
}

fn iso(input: &mut File, length: u64) -> Result<Preview> {
    let (mut primary, mut joliet) = (None, None);
    for sector in 16..272_u64 {
        if (sector + 1) * 2048 > length {
            break;
        }
        let descriptor = read_at(input, sector * 2048, 2048)?;
        if descriptor.get(1..6) != Some(b"CD001") || descriptor[6] != 1 {
            return hex(input,length,Some("Сигнатура ISO9660 / Joliet в образе не найдена. Другие файловые системы не монтируются."));
        }
        let kind = descriptor[0];
        if kind == 1 {
            primary = Some(descriptor.clone());
        }
        if kind == 2 && descriptor[88..90] == *b"%/" && matches!(descriptor[90], b'@' | b'C' | b'E')
        {
            joliet = Some(descriptor);
        }
        if kind == 255 {
            break;
        }
    }
    let unicode = joliet.is_some();
    let descriptor = joliet.or(primary).ok_or_else(invalid)?;
    let block = u16_at(&descriptor, 128, false)? as u64;
    if !(512..=32768).contains(&block) || descriptor[156] < 34 {
        return Err(invalid());
    }
    let root_offset = u32_at(&descriptor, 158, false)? as u64 * block;
    let root_length = u32_at(&descriptor, 166, false)? as u64;
    if root_offset > length || root_length > length - root_offset {
        return Err(invalid());
    }
    let decode = |bytes: &[u8]| -> String {
        if unicode {
            let words: Vec<u16> = bytes
                .as_chunks::<2>()
                .0
                .iter()
                .map(|p| u16::from_be_bytes(*p))
                .collect();
            String::from_utf16_lossy(&words)
        } else {
            String::from_utf8_lossy(bytes).into_owned()
        }
    };
    let label = decode(&descriptor[40..72])
        .trim_end_matches(['\0', ' '])
        .to_owned();
    let format = if unicode {
        "Joliet / ISO9660"
    } else {
        "ISO9660"
    };
    let mut text = format!("Образ {format} — без монтирования\n\nМетка тома: {label}\nРазмер тома: {} байт\nЛогический блок: {block} байт\n\nКорневой каталог\n\n",u32_at(&descriptor,80,false)? as u64 * block);
    let directory = read_at(
        input,
        root_offset,
        root_length.min(2 * 1024 * 1024) as usize,
    )?;
    let mut truncated = root_length > directory.len() as u64;
    let (mut offset, mut count) = (0, 0);
    while offset < directory.len() {
        let size = directory[offset] as usize;
        if size == 0 {
            offset = (offset / block as usize + 1) * block as usize;
            continue;
        }
        if size < 34 || size > directory.len() - offset {
            if truncated {
                break;
            }
            return Err(invalid());
        }
        let name_size = directory[offset + 32] as usize;
        if 33 + name_size > size {
            return Err(invalid());
        }
        let bytes = &directory[offset + 33..offset + 33 + name_size];
        if !(name_size == 1 && matches!(bytes[0], 0 | 1)) {
            if count == 256 {
                truncated = true;
                break;
            }
            let mut name = decode(bytes);
            if let Some(version) = name.rfind(';') {
                if name[version + 1..]
                    .chars()
                    .all(|value| value.is_ascii_digit())
                {
                    name.truncate(version);
                }
            }
            name = line(name.trim_end_matches('.'), 2000);
            let flags = directory[offset + 25];
            if flags & 2 != 0 {
                let _ = writeln!(text, "[папка] {name}/");
            } else {
                let _ = writeln!(
                    text,
                    "[файл]  {name}   •   {} байт{}",
                    u32_at(&directory, offset + 10, false)?,
                    if flags & 0x80 != 0 {
                        " (составная запись)"
                    } else {
                        ""
                    }
                );
            }
            count += 1;
        }
        offset += size;
    }
    if count == 0 {
        text.push_str("Корневой каталог пуст.\n");
    }
    if truncated {
        text.push_str("\n… показаны первые 256 записей / 2 МиБ каталога");
    }
    Ok(Preview::new(
        text,
        format!("{format} • корневой каталог • без монтирования"),
        truncated,
    ))
}

type OpenDb = unsafe extern "C" fn(*const c_char, *mut *mut c_void, c_int, *const c_char) -> c_int;
type CloseDb = unsafe extern "C" fn(*mut c_void) -> c_int;
type Prepare = unsafe extern "C" fn(
    *mut c_void,
    *const c_char,
    c_int,
    *mut *mut c_void,
    *mut *const c_char,
) -> c_int;
type Step = unsafe extern "C" fn(*mut c_void) -> c_int;
type Finalize = unsafe extern "C" fn(*mut c_void) -> c_int;
type ColumnCount = unsafe extern "C" fn(*mut c_void) -> c_int;
type ColumnName = unsafe extern "C" fn(*mut c_void, c_int) -> *const c_char;
type ColumnType = unsafe extern "C" fn(*mut c_void, c_int) -> c_int;
type ColumnText = unsafe extern "C" fn(*mut c_void, c_int) -> *const u8;
type ColumnBytes = unsafe extern "C" fn(*mut c_void, c_int) -> c_int;
type ColumnInt = unsafe extern "C" fn(*mut c_void, c_int) -> i64;
type ColumnDouble = unsafe extern "C" fn(*mut c_void, c_int) -> f64;
type Busy = unsafe extern "C" fn(*mut c_void, c_int) -> c_int;
type Limit = unsafe extern "C" fn(*mut c_void, c_int, c_int) -> c_int;
type ProgressCallback = unsafe extern "C" fn(*mut c_void) -> c_int;
type Progress = unsafe extern "C" fn(*mut c_void, c_int, Option<ProgressCallback>, *mut c_void);

struct SystemLibrary(windows::Win32::Foundation::HMODULE);
impl Drop for SystemLibrary {
    fn drop(&mut self) {
        // SAFETY: this is the one successful LoadLibraryEx reference owned here.
        unsafe {
            let _ = windows::Win32::Foundation::FreeLibrary(self.0);
        }
    }
}
struct SqliteApi {
    _library: SystemLibrary,
    open: OpenDb,
    close: CloseDb,
    prepare: Prepare,
    step: Step,
    finalize: Finalize,
    columns: ColumnCount,
    name: ColumnName,
    kind: ColumnType,
    text: ColumnText,
    bytes: ColumnBytes,
    integer: ColumnInt,
    float: ColumnDouble,
    busy: Busy,
    limit: Limit,
    progress: Progress,
}
impl SqliteApi {
    fn load() -> Result<Self> {
        use windows::core::{w, PCSTR};
        use windows::Win32::System::LibraryLoader::{
            GetProcAddress, LoadLibraryExW, LOAD_LIBRARY_SEARCH_SYSTEM32,
        };
        // Load only the OS-owned SQLite implementation, never a library beside the selected file.
        let library = SystemLibrary(
            unsafe { LoadLibraryExW(w!("winsqlite3.dll"), None, LOAD_LIBRARY_SEARCH_SYSTEM32) }
                .map_err(|_| WorkerError::Unsupported("Системный SQLite недоступен."))?,
        );
        macro_rules! function {
            ($name:literal,$ty:ty) => {{
                let address = unsafe { GetProcAddress(library.0,PCSTR(concat!($name,"\0").as_ptr())) }
                    .ok_or(WorkerError::Unsupported("Системный SQLite не поддерживает необходимые функции."))?;
                // SAFETY: the documented sqlite3 export uses exactly this C signature.
                unsafe { std::mem::transmute::<unsafe extern "system" fn()->isize,$ty>(address) }
            }};
        }
        Ok(Self {
            open: function!("sqlite3_open_v2", OpenDb),
            close: function!("sqlite3_close", CloseDb),
            prepare: function!("sqlite3_prepare_v2", Prepare),
            step: function!("sqlite3_step", Step),
            finalize: function!("sqlite3_finalize", Finalize),
            columns: function!("sqlite3_column_count", ColumnCount),
            name: function!("sqlite3_column_name", ColumnName),
            kind: function!("sqlite3_column_type", ColumnType),
            text: function!("sqlite3_column_text", ColumnText),
            bytes: function!("sqlite3_column_bytes", ColumnBytes),
            integer: function!("sqlite3_column_int64", ColumnInt),
            float: function!("sqlite3_column_double", ColumnDouble),
            busy: function!("sqlite3_busy_timeout", Busy),
            limit: function!("sqlite3_limit", Limit),
            progress: function!("sqlite3_progress_handler", Progress),
            _library: library,
        })
    }
}

struct Database<'a> {
    api: &'a SqliteApi,
    handle: *mut c_void,
    _deadline: Box<Instant>,
}
impl Drop for Database<'_> {
    fn drop(&mut self) {
        // SAFETY: all statements borrow Database and are finalized before it drops.
        unsafe {
            (self.api.progress)(self.handle, 0, None, ptr::null_mut());
            (self.api.close)(self.handle);
        }
    }
}
unsafe extern "C" fn sqlite_progress(context: *mut c_void) -> c_int {
    // SAFETY: Database retains this boxed Instant until the handler is removed.
    unsafe {
        (&*(context as *const Instant))
            .elapsed()
            .gt(&Duration::from_secs(3)) as c_int
    }
}
struct Statement<'db, 'api> {
    database: &'db Database<'api>,
    handle: *mut c_void,
}
impl Drop for Statement<'_, '_> {
    fn drop(&mut self) {
        unsafe {
            (self.database.api.finalize)(self.handle);
        }
    }
}
impl<'a> Database<'a> {
    fn open(api: &'a SqliteApi, path: &Path) -> Result<Self> {
        let filename = CString::new(path.to_str().ok_or(WorkerError::Unsupported(
            "Имя базы нельзя передать в UTF-8.",
        ))?)
        .map_err(|_| invalid())?;
        let mut handle = ptr::null_mut();
        // READONLY | NOMUTEX | PRIVATECACHE. No URI, CREATE, extensions or writes.
        let status = unsafe {
            (api.open)(
                filename.as_ptr(),
                &mut handle,
                0x1 | 0x8000 | 0x40000,
                ptr::null(),
            )
        };
        if status != 0 || handle.is_null() {
            if !handle.is_null() {
                unsafe {
                    (api.close)(handle);
                }
            }
            return Err(invalid());
        }
        let deadline = Box::new(Instant::now());
        unsafe {
            (api.busy)(handle, 100);
            (api.limit)(handle, 0, 2 * 1024 * 1024);
            (api.limit)(handle, 1, 256 * 1024);
            (api.limit)(handle, 2, 256);
            (api.limit)(handle, 3, 64);
            (api.progress)(
                handle,
                1000,
                Some(sqlite_progress),
                (&*deadline as *const Instant).cast_mut().cast(),
            );
        }
        let database = Self {
            api,
            handle,
            _deadline: deadline,
        };
        database.query("PRAGMA query_only=ON;", 0)?;
        database.query("PRAGMA trusted_schema=OFF;", 0)?;
        Ok(database)
    }
    fn statement(&self, sql: &str) -> Result<Statement<'_, 'a>> {
        let sql = CString::new(sql).map_err(|_| invalid())?;
        let mut statement = ptr::null_mut();
        let status = unsafe {
            (self.api.prepare)(
                self.handle,
                sql.as_ptr(),
                sql.as_bytes_with_nul().len() as c_int,
                &mut statement,
                ptr::null_mut(),
            )
        };
        if status != 0 || statement.is_null() {
            if !statement.is_null() {
                unsafe {
                    (self.api.finalize)(statement);
                }
            }
            return Err(invalid());
        }
        Ok(Statement {
            database: self,
            handle: statement,
        })
    }
    fn query(&self, sql: &str, maximum: usize) -> Result<Vec<Vec<String>>> {
        let statement = self.statement(sql)?;
        let mut rows = Vec::new();
        loop {
            let status = unsafe { (self.api.step)(statement.handle) };
            if status == 101 {
                break;
            }
            if status != 100 {
                return Err(invalid());
            }
            if rows.len() == maximum {
                break;
            }
            let columns = unsafe { (self.api.columns)(statement.handle) }.clamp(0, 256);
            rows.push(
                (0..columns)
                    .map(|column| sqlite_value(self.api, statement.handle, column))
                    .collect(),
            );
        }
        Ok(rows)
    }
}
fn sqlite_value(api: &SqliteApi, statement: *mut c_void, column: c_int) -> String {
    // SAFETY: a successful sqlite3_step owns this row until the next step/finalize.
    unsafe {
        match (api.kind)(statement, column) {
            1 => (api.integer)(statement, column).to_string(),
            2 => (api.float)(statement, column).to_string(),
            4 => format!("<BLOB {} байт>", (api.bytes)(statement, column).max(0)),
            5 => "NULL".to_owned(),
            _ => {
                let length = (api.bytes)(statement, column).clamp(0, 2048) as usize;
                let pointer = (api.text)(statement, column);
                if pointer.is_null() {
                    return String::new();
                }
                line(
                    &String::from_utf8_lossy(std::slice::from_raw_parts(pointer, length)),
                    500,
                )
            }
        }
    }
}
fn ordinary_table(sql: &str) -> bool {
    let bytes = sql.as_bytes();
    let mut position = 0;
    let mut word = || -> String {
        loop {
            while position < bytes.len() && bytes[position].is_ascii_whitespace() {
                position += 1;
            }
            if bytes.get(position..position + 2) == Some(b"--") {
                while position < bytes.len() && bytes[position] != b'\n' {
                    position += 1;
                }
            } else if bytes.get(position..position + 2) == Some(b"/*") {
                position += 2;
                while position + 1 < bytes.len() && &bytes[position..position + 2] != b"*/" {
                    position += 1;
                }
                position = (position + 2).min(bytes.len());
            } else {
                break;
            }
        }
        let start = position;
        while position < bytes.len() && bytes[position].is_ascii_alphabetic() {
            position += 1;
        }
        String::from_utf8_lossy(&bytes[start..position]).to_ascii_uppercase()
    };
    word() == "CREATE" && word() == "TABLE"
}
fn sqlite(path: &Path, header: &[u8]) -> Result<Preview> {
    let api = SqliteApi::load()?;
    let database = Database::open(&api, path)?;
    let schema = database.query("SELECT name,type,sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type,name LIMIT 33;",33)?;
    let mut truncated = schema.len() > 32;
    let page = u16_at(header, 16, true)?;
    let mut text = format!("База данных SQLite — только чтение\nРазмер страницы: {} байт\nДо 8 обычных таблиц, до 10 строк в каждой. Представления и виртуальные таблицы не выполняются.\n\n",if page==1 {65536} else {page as u32});
    let mut tables = 0;
    for row in schema.iter().take(32) {
        if row.len() < 3 {
            return Err(invalid());
        }
        let (name, kind, sql) = (&row[0], &row[1], &row[2]);
        let _ = writeln!(text, "{kind}: {}\n{}", line(name, 500), clip(sql, 1500));
        if kind != "table" || !ordinary_table(sql) {
            text.push('\n');
            continue;
        }
        tables += 1;
        if tables > 8 {
            truncated = true;
            text.push_str("Данные этой таблицы не загружены.\n\n");
            continue;
        }
        let quoted = name.replace('"', "\"\"");
        let statement = database.statement(&format!("SELECT * FROM \"{quoted}\" LIMIT 11;"))?;
        let columns = unsafe { (api.columns)(statement.handle) }.clamp(0, 256);
        let names: Vec<String> = (0..columns)
            .map(|index| unsafe {
                let name = (api.name)(statement.handle, index);
                if name.is_null() {
                    "?".to_owned()
                } else {
                    line(&CStr::from_ptr(name).to_string_lossy(), 100)
                }
            })
            .collect();
        let _ = writeln!(text, "{}", names.join(" | "));
        let mut count = 0;
        loop {
            let status = unsafe { (api.step)(statement.handle) };
            if status == 101 {
                break;
            }
            if status != 100 {
                return Err(invalid());
            }
            count += 1;
            if count > 10 {
                truncated = true;
                text.push_str("… показаны первые 10 строк\n");
                break;
            }
            let values: Vec<String> = (0..columns)
                .map(|index| sqlite_value(&api, statement.handle, index))
                .collect();
            let _ = writeln!(text, "{}", values.join(" | "));
        }
        if count == 0 {
            text.push_str("(таблица пуста)\n");
        }
        text.push('\n');
        if text.len() > 128 * 1024 {
            truncated = true;
            break;
        }
    }
    if schema.is_empty() {
        text.push_str("Пользовательских таблиц нет.\n");
    }
    if truncated {
        text.push_str("\nПредпросмотр ограничен; исходная база не изменена.");
    }
    Ok(Preview::new(
        text,
        "SQLite • схема и первые строки • только чтение",
        truncated,
    ))
}

fn events(path: &Path) -> Result<Preview> {
    use windows::core::PCWSTR;
    use windows::Win32::System::EventLog::*;
    struct Event(EVT_HANDLE);
    impl Drop for Event {
        fn drop(&mut self) {
            unsafe {
                let _ = EvtClose(self.0);
            }
        }
    }
    let filename: Vec<u16> = path.as_os_str().encode_wide().chain(Some(0)).collect();
    let query = Event(unsafe {
        EvtQuery(
            EVT_HANDLE(0),
            PCWSTR(filename.as_ptr()),
            PCWSTR::null(),
            EvtQueryFilePath.0 | EvtQueryReverseDirection.0,
        )
    }?);
    let mut text="Журнал событий Windows — последние записи файла\nXML-метаданные; DLL провайдеров не загружаются.\n\n".to_owned();
    let (mut count, mut truncated) = (0, false);
    loop {
        let (mut handles, mut returned) = ([0_isize; 1], 0_u32);
        if let Err(error) = unsafe { EvtNext(query.0, &mut handles, 250, 0, &mut returned) } {
            if error.code().0 as u32 & 0xFFFF == 259 {
                break;
            }
            return Err(error.into());
        }
        if returned == 0 {
            break;
        }
        let event = Event(EVT_HANDLE(handles[0]));
        if count == 64 {
            truncated = true;
            break;
        }
        let (mut needed, mut properties) = (0_u32, 0_u32);
        let _ = unsafe {
            EvtRender(
                EVT_HANDLE(0),
                event.0,
                EvtRenderEventXml.0,
                0,
                None,
                &mut needed,
                &mut properties,
            )
        };
        if needed == 0 || needed > 256 * 1024 {
            return Err(invalid());
        }
        let mut buffer = vec![0_u16; (needed as usize).div_ceil(2)];
        unsafe {
            EvtRender(
                EVT_HANDLE(0),
                event.0,
                EvtRenderEventXml.0,
                (buffer.len() * 2) as u32,
                Some(buffer.as_mut_ptr().cast()),
                &mut needed,
                &mut properties,
            )
        }?;
        let end = buffer
            .iter()
            .position(|&value| value == 0)
            .unwrap_or(buffer.len());
        let xml = String::from_utf16_lossy(&buffer[..end]);
        let _ = writeln!(text, "{}\n{}\n", count + 1, clip(&xml, 8000));
        if xml.chars().count() > 8000 {
            truncated = true;
        }
        count += 1;
        if text.len() > MAX_TEXT {
            truncated = true;
            break;
        }
    }
    if count == 0 {
        text.push_str("Журнал пуст.\n");
    }
    if truncated {
        text.push_str("… показаны последние 64 события / ограниченный текст");
    }
    Ok(Preview::new(
        text,
        format!("EVTX • {count} событий • только чтение"),
        truncated,
    ))
}

fn certificates(path: &Path, input: &mut File, length: u64) -> Result<Preview> {
    use windows::Win32::Security::Cryptography::{CryptStringToBinaryA, CRYPT_STRING_BASE64HEADER};
    if length > 4 * 1024 * 1024 {
        return Err(WorkerError::Invalid("Контейнер сертификатов больше 4 МиБ."));
    }
    let extension = path
        .extension()
        .and_then(|value| value.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase();
    // PFX imports can involve private-key providers. Keep that specialized,
    // ephemeral-key handling in the existing fallback, rather than importing keys.
    if matches!(extension.as_str(), "pfx" | "p12") {
        return Err(WorkerError::Unsupported(
            "PKCS#12 использует существующий обработчик с эфемерными ключами.",
        ));
    }
    let bytes = read_at(input, 0, length as usize)?;
    let pem = String::from_utf8_lossy(&bytes);
    let mut text = "Сертификаты X.509 — открытые метаданные\n\n".to_owned();
    let (mut count, mut truncated) = (0, false);
    if pem.contains("-----BEGIN") {
        let mut remaining = pem.as_ref();
        while let Some(start) = remaining.find("-----BEGIN CERTIFICATE-----") {
            let block = &remaining[start..];
            let Some(end) = block.find("-----END CERTIFICATE-----") else {
                break;
            };
            let end = end + "-----END CERTIFICATE-----".len();
            if count == 16 {
                truncated = true;
                break;
            }
            let block = &block[..end];
            let mut size = 0;
            unsafe {
                CryptStringToBinaryA(
                    block.as_bytes(),
                    CRYPT_STRING_BASE64HEADER,
                    None,
                    &mut size,
                    None,
                    None,
                )
            }?;
            if size > 4 * 1024 * 1024 {
                return Err(invalid());
            }
            let mut der = vec![0_u8; size as usize];
            unsafe {
                CryptStringToBinaryA(
                    block.as_bytes(),
                    CRYPT_STRING_BASE64HEADER,
                    Some(der.as_mut_ptr()),
                    &mut size,
                    None,
                    None,
                )
            }?;
            der.truncate(size as usize);
            let store = CertificateStore::from_blob(&mut der)?;
            let (added, more) = append_certificates(&store, &mut text, 16 - count)?;
            count += added;
            truncated |= more;
            remaining = &remaining[start + end..];
        }
        if count == 0 {
            return Ok(Preview::new("PEM-контейнер не содержит открытых сертификатов X.509.\n\nЗакрытые ключи и их содержимое в предпросмотре не показываются.".to_owned(),"PEM • открытых сертификатов нет",false));
        }
    } else {
        let store = CertificateStore::from_file(path)?;
        let (added, more) = append_certificates(&store, &mut text, 16)?;
        count = added;
        truncated = more;
    }
    text.push_str("Цепочка доверия и отзыв сертификата не проверяются; сетевых запросов нет.\n");
    if truncated {
        text.push_str("Показаны первые 16 сертификатов.\n");
    }
    Ok(Preview::new(
        text,
        format!("X.509 • {count} сертификатов • локальные метаданные"),
        truncated,
    ))
}

struct CertificateStore {
    store: windows::Win32::Security::Cryptography::HCERTSTORE,
    message: *mut c_void,
}
impl Drop for CertificateStore {
    fn drop(&mut self) {
        unsafe {
            if !self.message.is_null() {
                let _ = windows::Win32::Security::Cryptography::CryptMsgClose(Some(
                    self.message.cast_const(),
                ));
            }
            if !self.store.0.is_null() {
                let _ = windows::Win32::Security::Cryptography::CertCloseStore(self.store, 0);
            }
        }
    }
}
impl CertificateStore {
    fn query(
        kind: windows::Win32::Security::Cryptography::CERT_QUERY_OBJECT_TYPE,
        object: *const c_void,
    ) -> Result<Self> {
        use windows::Win32::Security::Cryptography::*;
        let mut store = Self {
            store: HCERTSTORE::default(),
            message: ptr::null_mut(),
        };
        // Public cert/PKCS#7 only: no PFX import, private key persistence or trust/network queries.
        let contents = CERT_QUERY_CONTENT_TYPE_FLAGS(
            CERT_QUERY_CONTENT_FLAG_CERT.0
                | CERT_QUERY_CONTENT_FLAG_PKCS7_SIGNED.0
                | CERT_QUERY_CONTENT_FLAG_PKCS7_UNSIGNED.0,
        );
        unsafe {
            CryptQueryObject(
                kind,
                object,
                contents,
                CERT_QUERY_FORMAT_FLAG_ALL,
                0,
                None,
                None,
                None,
                Some(&mut store.store),
                Some(&mut store.message),
                None,
            )
        }?;
        if store.store.0.is_null() {
            return Err(invalid());
        }
        Ok(store)
    }
    fn from_file(path: &Path) -> Result<Self> {
        let filename: Vec<u16> = path.as_os_str().encode_wide().chain(Some(0)).collect();
        Self::query(
            windows::Win32::Security::Cryptography::CERT_QUERY_OBJECT_FILE,
            filename.as_ptr().cast(),
        )
    }
    fn from_blob(bytes: &mut [u8]) -> Result<Self> {
        use windows::Win32::Security::Cryptography::*;
        let blob = CRYPT_INTEGER_BLOB {
            cbData: bytes.len() as u32,
            pbData: bytes.as_mut_ptr(),
        };
        Self::query(
            CERT_QUERY_OBJECT_BLOB,
            (&blob as *const CRYPT_INTEGER_BLOB).cast(),
        )
    }
}
struct CertificateCursor<'a> {
    store: &'a CertificateStore,
    current: *mut windows::Win32::Security::Cryptography::CERT_CONTEXT,
}
impl Drop for CertificateCursor<'_> {
    fn drop(&mut self) {
        if !self.current.is_null() {
            unsafe {
                let _ = windows::Win32::Security::Cryptography::CertFreeCertificateContext(Some(
                    self.current,
                ));
            }
        }
    }
}
impl CertificateCursor<'_> {
    fn next(&mut self) -> Option<*const windows::Win32::Security::Cryptography::CERT_CONTEXT> {
        let previous = if self.current.is_null() {
            None
        } else {
            Some(self.current.cast_const())
        };
        self.current = ptr::null_mut();
        // CertEnumCertificatesInStore releases the previous context, including on end/error.
        self.current = unsafe {
            windows::Win32::Security::Cryptography::CertEnumCertificatesInStore(
                self.store.store,
                previous,
            )
        };
        if self.current.is_null() {
            None
        } else {
            Some(self.current.cast_const())
        }
    }
}
fn append_certificates(
    store: &CertificateStore,
    text: &mut String,
    limit: usize,
) -> Result<(usize, bool)> {
    use windows::Win32::Security::Cryptography::*;
    let mut cursor = CertificateCursor {
        store,
        current: ptr::null_mut(),
    };
    let mut count = 0;
    while let Some(context) = cursor.next() {
        if count == limit {
            return Ok((count, true));
        }
        let name = |flags: u32| unsafe {
            let size = CertGetNameStringW(context, CERT_NAME_RDN_TYPE, flags, None, None);
            if size == 0 || size > 16 * 1024 {
                return String::new();
            }
            let mut buffer = vec![0_u16; size as usize];
            let used =
                CertGetNameStringW(context, CERT_NAME_RDN_TYPE, flags, None, Some(&mut buffer));
            let end = (used.saturating_sub(1) as usize).min(buffer.len());
            line(&String::from_utf16_lossy(&buffer[..end]), 2000)
        };
        let (mut hash, mut size) = ([0_u8; 32], 32_u32);
        unsafe {
            CertGetCertificateContextProperty(
                context,
                CERT_SHA256_HASH_PROP_ID,
                Some(hash.as_mut_ptr().cast()),
                &mut size,
            )
        }?;
        if size != 32 {
            return Err(invalid());
        }
        let fingerprint: String = hash.iter().map(|value| format!("{value:02X}")).collect();
        let certificate = unsafe { &*context };
        if certificate.pCertInfo.is_null() {
            return Err(invalid());
        }
        let info = unsafe { &*certificate.pCertInfo };
        let serial = if info.SerialNumber.cbData > 4096 || info.SerialNumber.pbData.is_null() {
            String::new()
        } else {
            unsafe {
                std::slice::from_raw_parts(
                    info.SerialNumber.pbData,
                    info.SerialNumber.cbData as usize,
                )
            }
            .iter()
            .rev()
            .map(|value| format!("{value:02X}"))
            .collect()
        };
        let oid = |pointer: windows::core::PSTR| unsafe {
            if pointer.0.is_null() {
                String::new()
            } else {
                line(&CStr::from_ptr(pointer.0.cast()).to_string_lossy(), 200)
            }
        };
        let filetime = |time: windows::Win32::Foundation::FILETIME| {
            let ticks = ((time.dwHighDateTime as u64) << 32) | time.dwLowDateTime as u64;
            if ticks < 116_444_736_000_000_000 {
                "дата недоступна".to_owned()
            } else {
                timestamp((ticks - 116_444_736_000_000_000) as f64 / 10_000_000.0)
            }
        };
        let _=writeln!(text,"Владелец: {}\nИздатель: {}\nСрок: {} — {}\nСерийный номер: {serial}\nSHA-256: {fingerprint}\nОткрытый ключ: {}\nПодпись: {}\n",
            name(0),name(CERT_NAME_ISSUER_FLAG),filetime(info.NotBefore),filetime(info.NotAfter),oid(info.SubjectPublicKeyInfo.Algorithm.pszObjId),oid(info.SignatureAlgorithm.pszObjId));
        count += 1;
    }
    Ok((count, false))
}
