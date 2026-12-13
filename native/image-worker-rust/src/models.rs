//! Bounded model preflight and companion manifest. Rendering stays in the existing viewer.
use crate::{Result, WorkerError};
use std::collections::HashSet;
use std::fs::{self, File};
use std::io::{self, Read, Seek, SeekFrom, Write};
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};

const MAX_FILE: u64 = 128 * 1024 * 1024;
const MAX_TOTAL: u64 = 256 * 1024 * 1024;
const MAX_TRIANGLES: u64 = 500_000;
const SKIP_ATTRIBUTES: u32 = 0x400 | 0x2 | 0x4;
const COMPLEXITY: &str =
    "Модель слишком сложная для быстрого предпросмотра. Откройте её в CAD-приложении.";
const EXTENSIONS: &[&str] = &[
    "step", "stp", "iges", "igs", "brep", "brp", "fcstd", "stl", "obj", "3mf", "ply", "off", "amf",
    "3ds", "dae", "fbx", "gltf", "glb", "wrl", "3dm", "ifc", "bim",
];
const COMPANIONS: &[&str] = &[
    "mtl", "bin", "png", "jpg", "jpeg", "bmp", "webp", "gif", "tga", "dds", "ktx2",
];

pub(crate) fn render(kind: &str, path: &Path, out: Option<&Path>) -> Result<String> {
    if kind != "model" || !EXTENSIONS.contains(&extension(path).as_str()) {
        return Err(WorkerError::Unsupported(
            "Этот 3D-формат не поддерживается обработчиком Rust.",
        ));
    }
    let path = std::path::absolute(path)?;
    let metadata = fs::metadata(&path)?;
    if !metadata.is_file() {
        return Err(WorkerError::Invalid("Файл модели больше не существует."));
    }
    if metadata.len() > MAX_FILE {
        return Err(WorkerError::Invalid(
            "Модель слишком большая для быстрого предпросмотра (более 128 МБ).",
        ));
    }
    if has_reparse_point(&path)? {
        return Err(WorkerError::Invalid(
            "Для предпросмотра модели откройте исходный файл вместо символической ссылки.",
        ));
    }
    validate_complexity(&path, metadata.len())?;
    let name = path
        .file_name()
        .and_then(|value| value.to_str())
        .ok_or(WorkerError::Unsupported(
            "Имя модели нельзя передать в UTF-8.",
        ))?
        .to_owned();
    let mut files = vec![(name, path.clone())];
    if matches!(
        extension(&path).as_str(),
        "obj" | "gltf" | "dae" | "fbx" | "3ds" | "3dm"
    ) {
        let parent = path
            .parent()
            .ok_or(WorkerError::Invalid("У модели нет родительской папки."))?;
        let mut scan = CompanionScan {
            root: parent,
            files: &mut files,
            total: metadata.len(),
            visited: 0,
            seen: HashSet::new(),
        };
        scan.walk(parent, 0)?;
    }
    // Preserve selected-model-first ordering, matching the C# dictionary's insertion order.
    let mut output = Vec::new();
    output.write_all(b"{\"Files\":{")?;
    for (index, (name, filename)) in files.iter().enumerate() {
        if index != 0 {
            output.write_all(b",")?;
        }
        write_json(&mut output, name)?;
        output.write_all(b":")?;
        write_json(
            &mut output,
            filename.to_str().ok_or(WorkerError::Unsupported(
                "Имя файла нельзя передать в UTF-8.",
            ))?,
        )?;
    }
    output.write_all(b"}}")?;
    crate::write_payload_bytes(out, &output)?;
    Ok("3D • проверка модели и ограниченный список сопутствующих файлов".to_owned())
}

fn write_json(output: &mut Vec<u8>, value: &str) -> Result<()> {
    serde_json::to_writer(output, value).map_err(io::Error::other)?;
    Ok(())
}

fn extension(path: &Path) -> String {
    path.extension()
        .and_then(|value| value.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase()
}

fn has_reparse_point(path: &Path) -> Result<bool> {
    for ancestor in path.ancestors() {
        if fs::symlink_metadata(ancestor)?.file_attributes() & 0x400 != 0 {
            return Ok(true);
        }
    }
    Ok(false)
}

struct CompanionScan<'a> {
    root: &'a Path,
    files: &'a mut Vec<(String, PathBuf)>,
    total: u64,
    visited: usize,
    seen: HashSet<String>,
}

impl CompanionScan<'_> {
    fn walk(&mut self, directory: &Path, depth: u8) -> Result<()> {
        let entries = match fs::read_dir(directory) {
            Ok(entries) => entries,
            Err(error)
                if matches!(
                    error.kind(),
                    io::ErrorKind::PermissionDenied | io::ErrorKind::NotFound
                ) =>
            {
                return Ok(())
            }
            Err(error) => return Err(error.into()),
        };
        for entry in entries {
            if self.visited >= 4096 || self.files.len() >= 128 {
                break;
            }
            let entry = match entry {
                Ok(value) => value,
                Err(_) => continue,
            };
            // Count directory entries too, so huge trees of empty directories remain bounded.
            self.visited += 1;
            let path = entry.path();
            let metadata = match fs::symlink_metadata(&path) {
                Ok(value) => value,
                Err(_) => continue,
            };
            if metadata.file_attributes() & SKIP_ATTRIBUTES != 0 {
                continue;
            }
            if metadata.is_dir() {
                if depth < 2 {
                    self.walk(&path, depth + 1)?;
                }
                continue;
            }
            if !metadata.is_file()
                || !COMPANIONS.contains(&extension(&path).as_str())
                || metadata.len() > 32 * 1024 * 1024
            {
                continue;
            }
            if self.total > MAX_TOTAL.saturating_sub(metadata.len()) {
                continue;
            }
            let relative = path
                .strip_prefix(self.root)
                .map_err(|_| WorkerError::Invalid("Файл выходит за пределы папки модели."))?;
            let relative = relative
                .to_str()
                .ok_or(WorkerError::Unsupported(
                    "Имя файла нельзя передать в UTF-8.",
                ))?
                .replace('\\', "/");
            // Ordinal filename casing does not expand one character into
            // several (for example German sharp-s must not collide with "SS").
            let case_key: String = relative
                .chars()
                .map(|value| {
                    let mut upper = value.to_uppercase();
                    match (upper.next(), upper.next()) {
                        (Some(one), None) => one,
                        _ => value,
                    }
                })
                .collect();
            if !self.seen.insert(case_key) {
                continue;
            }
            self.total += metadata.len();
            self.files.push((relative, path));
        }
        Ok(())
    }
}

fn validate_complexity(path: &Path, length: u64) -> Result<()> {
    let extension = extension(path);
    if !matches!(extension.as_str(), "stl" | "obj" | "3mf" | "fcstd" | "amf") {
        return Ok(());
    }
    let mut input = File::open(path)?;
    let mut header = [0_u8; 84];
    let header_len = input.read(&mut header)?;
    if extension == "stl" && header_len == header.len() {
        let triangles = u32::from_le_bytes([header[80], header[81], header[82], header[83]]) as u64;
        if length >= 84 + triangles * 50 {
            if triangles > MAX_TRIANGLES {
                return Err(WorkerError::Invalid(COMPLEXITY));
            }
            return Ok(());
        }
    }
    input.seek(SeekFrom::Start(0))?;
    if matches!(extension.as_str(), "3mf" | "fcstd")
        || extension == "amf" && header_len >= 4 && header[..2] == *b"PK"
    {
        let mut archive = zip::ZipArchive::new(input)
            .map_err(|_| WorkerError::Invalid("Контейнер модели повреждён."))?;
        if archive.len() > 4096 {
            return Err(WorkerError::Invalid(COMPLEXITY));
        }
        let mut total = 0_u64;
        for index in 0..archive.len() {
            let entry = archive
                .by_index_raw(index)
                .map_err(|_| WorkerError::Invalid("Контейнер модели повреждён."))?;
            let size = entry.size();
            if size > MAX_FILE || total > MAX_TOTAL.saturating_sub(size) {
                return Err(WorkerError::Invalid(COMPLEXITY));
            }
            total += size;
        }
        return Ok(());
    }
    if !matches!(extension.as_str(), "stl" | "obj") {
        return Ok(());
    }
    let mut state = AsciiBudget::default();
    let mut buffer = [0_u8; 64 * 1024];
    loop {
        let count = input.read(&mut buffer)?;
        if count == 0 {
            break;
        }
        for &value in &buffer[..count] {
            if matches!(value, b'\r' | b'\n') {
                state.finish(&extension)?;
                continue;
            }
            if state.comment {
                continue;
            }
            if value == b'#' {
                state.comment = true;
                continue;
            }
            if matches!(value, b'\t' | b' ') {
                state.in_word = false;
                continue;
            }
            if !state.in_word {
                state.words += 1;
                state.in_word = true;
            }
            if state.words == 1 && state.keyword_len < state.keyword.len() {
                state.keyword[state.keyword_len] = value;
                state.keyword_len += 1;
            }
        }
    }
    state.finish(&extension)
}

#[derive(Default)]
struct AsciiBudget {
    keyword: [u8; 8],
    keyword_len: usize,
    words: u64,
    in_word: bool,
    comment: bool,
    triangles: u64,
    vectors: u64,
}
impl AsciiBudget {
    fn finish(&mut self, extension: &str) -> Result<()> {
        let keyword = &self.keyword[..self.keyword_len];
        if extension == "obj" && keyword == b"f" {
            self.triangles += self.words.saturating_sub(3);
        } else if extension == "stl" && keyword == b"facet" {
            self.triangles += 1;
        }
        if extension == "obj" && matches!(keyword, b"v" | b"vn" | b"vt") {
            self.vectors += 1;
        }
        if self.triangles > MAX_TRIANGLES || self.vectors > MAX_TRIANGLES * 3 {
            return Err(WorkerError::Invalid(COMPLEXITY));
        }
        self.keyword_len = 0;
        self.words = 0;
        self.in_word = false;
        self.comment = false;
        Ok(())
    }
}
