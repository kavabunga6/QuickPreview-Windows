use crate::{Result, WorkerError};
use quick_xml::{events::Event, Reader};
use roxmltree::{Document, Node};
use std::collections::HashMap;
use std::fs::File;
use std::io::Read;
use std::path::Path;
use zip::ZipArchive;

pub(super) const MAX_CHARS: usize = 500_000;
pub(super) const MAX_XML: usize = 8 * 1024 * 1024;
pub(super) const MAX_FILE: u64 = 256 * 1024 * 1024;
pub(super) fn invalid() -> WorkerError {
    WorkerError::Invalid("Файл повреждён или содержит неподдерживаемые данные.")
}
pub(super) fn extension(path: &Path) -> String {
    path.extension()
        .unwrap_or_default()
        .to_string_lossy()
        .to_ascii_lowercase()
}
pub(super) fn number(value: &str, fallback: f64) -> f64 {
    value
        .parse::<f64>()
        .ok()
        .filter(|v| v.is_finite())
        .unwrap_or(fallback)
}
pub(super) fn integer(value: &str, fallback: usize) -> usize {
    value.parse().unwrap_or(fallback)
}
pub(super) fn boolean(value: &str) -> bool {
    value == "1" || value.eq_ignore_ascii_case("true")
}
pub(super) fn attr<'a, 'input>(node: Node<'a, 'input>, name: &str) -> &'a str {
    node.attributes()
        .find(|a| a.name() == name)
        .map(|a| a.value())
        .unwrap_or("")
}
pub(super) fn child<'a, 'input>(node: Node<'a, 'input>, name: &str) -> Option<Node<'a, 'input>> {
    node.children()
        .find(|n| n.is_element() && n.tag_name().name() == name)
}
pub(super) fn relationship_id<'a, 'input>(node: Node<'a, 'input>) -> &'a str {
    node.attributes()
        .find(|a| {
            a.name() == "id"
                && a.namespace()
                    .is_some_and(|ns| ns.ends_with("/relationships"))
        })
        .map(|a| a.value())
        .unwrap_or_else(|| attr(node, "id"))
}
pub(super) fn descendants_text(node: Node<'_, '_>) -> String {
    node.descendants()
        .filter_map(|n| if n.is_text() { n.text() } else { None })
        .collect()
}
pub(super) fn bounded_text(value: &str, budget: &mut usize, truncated: &mut bool) -> String {
    let remaining = MAX_CHARS.saturating_sub(*budget);
    let text: String = value.chars().take(remaining.min(16_384)).collect();
    let count = text.chars().count();
    *budget += count;
    if count < value.chars().count() {
        *truncated = true;
    }
    text
}
pub(super) fn read_file(path: &Path, maximum: usize) -> Result<(Vec<u8>, bool)> {
    let file = File::open(path)?;
    let truncated = file.metadata()?.len() > maximum as u64;
    let mut bytes = Vec::new();
    file.take(maximum as u64).read_to_end(&mut bytes)?;
    Ok((bytes, truncated))
}
pub(super) fn decode(bytes: &[u8]) -> String {
    if bytes.starts_with(&[0xFF, 0xFE, 0, 0]) || bytes.starts_with(&[0, 0, 0xFE, 0xFF]) {
        let little = bytes[0] == 0xFF;
        return bytes[4..]
            .as_chunks::<4>()
            .0
            .iter()
            .map(|p| {
                let n = if little {
                    u32::from_le_bytes([p[0], p[1], p[2], p[3]])
                } else {
                    u32::from_be_bytes([p[0], p[1], p[2], p[3]])
                };
                char::from_u32(n).unwrap_or('\u{FFFD}')
            })
            .collect();
    }
    if bytes.starts_with(&[0xFF, 0xFE]) || bytes.starts_with(&[0xFE, 0xFF]) {
        return utf16(&bytes[2..], bytes[0] == 0xFF);
    }
    let bytes = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes);
    if bytes.len() >= 4 {
        let pairs = bytes
            .as_chunks::<2>()
            .0
            .iter()
            .take(2048)
            .collect::<Vec<_>>();
        let even_zero = pairs.iter().filter(|p| p[0] == 0).count();
        let odd_zero = pairs.iter().filter(|p| p[1] == 0).count();
        if odd_zero > pairs.len() / 3 && even_zero < pairs.len() / 10 {
            return utf16(bytes, true);
        }
        if even_zero > pairs.len() / 3 && odd_zero < pairs.len() / 10 {
            return utf16(bytes, false);
        }
    }
    match std::str::from_utf8(bytes) {
        Ok(text) => text.to_owned(),
        Err(_) => encoding_rs::WINDOWS_1251.decode(bytes).0.into_owned(),
    }
}
fn utf16(bytes: &[u8], little: bool) -> String {
    let units: Vec<_> = bytes
        .as_chunks::<2>()
        .0
        .iter()
        .map(|p| {
            if little {
                u16::from_le_bytes([p[0], p[1]])
            } else {
                u16::from_be_bytes([p[0], p[1]])
            }
        })
        .collect();
    String::from_utf16_lossy(&units)
}

pub(super) fn xml(text: &str) -> Result<Document<'_>> {
    if text.len() > MAX_XML {
        return Err(WorkerError::Invalid(
            "XML документа превышает предел предпросмотра.",
        ));
    }
    let mut reader = Reader::from_str(text);
    let mut depth = 0usize;
    let mut nodes = 0usize;
    loop {
        match reader.read_event().map_err(|_| invalid())? {
            Event::Start(_) => {
                depth += 1;
                nodes += 1;
                if depth > 128 || nodes > 300_000 {
                    return Err(WorkerError::Invalid(
                        "XML содержит слишком много вложенных элементов.",
                    ));
                }
            }
            Event::Empty(_) => {
                nodes += 1;
                if depth >= 128 || nodes > 300_000 {
                    return Err(WorkerError::Invalid(
                        "XML содержит слишком много вложенных элементов.",
                    ));
                }
            }
            Event::End(_) => depth = depth.saturating_sub(1),
            Event::DocType(_) => {
                return Err(WorkerError::Invalid("DTD в документе не поддерживается."))
            }
            Event::Eof => break,
            _ => {}
        }
    }
    Document::parse_with_options(
        text,
        roxmltree::ParsingOptions {
            allow_dtd: false,
            nodes_limit: 300_000,
        },
    )
    .map_err(|_| invalid())
}

pub(super) struct Package {
    archive: ZipArchive<File>,
    expanded: u64,
}
impl Package {
    pub(super) fn open(path: &Path) -> Result<Self> {
        let file = File::open(path)?;
        if file.metadata()?.len() > MAX_FILE {
            return Err(WorkerError::Invalid(
                "Документ слишком большой для быстрого предпросмотра.",
            ));
        }
        let archive = ZipArchive::new(file).map_err(|_| invalid())?;
        if archive.len() > 20_000 {
            return Err(WorkerError::Invalid(
                "Документ содержит слишком много частей.",
            ));
        }
        Ok(Self {
            archive,
            expanded: 0,
        })
    }
    pub(super) fn names(&self) -> Vec<String> {
        self.archive.file_names().map(str::to_owned).collect()
    }
    pub(super) fn contains(&self, path: &str) -> bool {
        self.archive.index_for_name(path).is_some()
    }
    pub(super) fn read(&mut self, path: &str) -> Result<String> {
        let bytes = self.bytes(path, MAX_XML)?;
        Ok(decode(&bytes))
    }
    pub(super) fn bytes(&mut self, path: &str, maximum: usize) -> Result<Vec<u8>> {
        let mut file = self.archive.by_name(path).map_err(|_| invalid())?;
        if file.size() > maximum as u64
            || self.expanded.saturating_add(file.size()) > 64 * 1024 * 1024
        {
            return Err(WorkerError::Invalid(
                "Распакованный документ превышает предел предпросмотра.",
            ));
        }
        let mut bytes = Vec::new();
        file.by_ref()
            .take(maximum as u64 + 1)
            .read_to_end(&mut bytes)?;
        if bytes.len() > maximum {
            return Err(WorkerError::Invalid(
                "Часть документа слишком большая для предпросмотра.",
            ));
        }
        self.expanded += bytes.len() as u64;
        Ok(bytes)
    }
    pub(super) fn relationship_main(&mut self, fallback: &str) -> Result<String> {
        if self.contains("_rels/.rels") {
            let text = self.read("_rels/.rels")?;
            let document = xml(&text)?;
            if let Some(node) = document.descendants().find(|n| {
                n.is_element()
                    && n.tag_name().name() == "Relationship"
                    && attr(*n, "Type").ends_with("/officeDocument")
            }) {
                if attr(node, "TargetMode") != "External" {
                    return resolve("", attr(node, "Target"));
                }
            }
        }
        if self.contains(fallback) {
            Ok(fallback.to_owned())
        } else {
            Err(invalid())
        }
    }
    pub(super) fn relationships(
        &mut self,
        part: &str,
    ) -> Result<HashMap<String, (String, String)>> {
        let (directory, file) = part.rsplit_once('/').unwrap_or(("", part));
        let relation = if directory.is_empty() {
            format!("_rels/{file}.rels")
        } else {
            format!("{directory}/_rels/{file}.rels")
        };
        let mut result = HashMap::new();
        if self.contains(&relation) {
            let text = self.read(&relation)?;
            let document = xml(&text)?;
            for node in document
                .descendants()
                .filter(|n| n.is_element() && n.tag_name().name() == "Relationship")
            {
                if attr(node, "TargetMode") != "External" {
                    result.insert(
                        attr(node, "Id").to_owned(),
                        (
                            resolve(part, attr(node, "Target"))?,
                            attr(node, "Type").to_owned(),
                        ),
                    );
                }
            }
        }
        Ok(result)
    }
}

pub(super) fn resolve(base: &str, target: &str) -> Result<String> {
    if target.contains('\\') || target.contains(':') || target.contains('\0') {
        return Err(invalid());
    }
    let mut parts = if target.starts_with('/') {
        Vec::new()
    } else {
        base.rsplit_once('/')
            .map(|(dir, _)| {
                dir.split('/')
                    .filter(|s| !s.is_empty())
                    .map(str::to_owned)
                    .collect()
            })
            .unwrap_or_default()
    };
    for part in target.trim_start_matches('/').split('/') {
        match part {
            "" | "." => {}
            ".." => {
                if parts.pop().is_none() {
                    return Err(invalid());
                }
            }
            _ => parts.push(part.to_owned()),
        }
    }
    Ok(parts.join("/"))
}

pub(super) fn inline_text(node: Node<'_, '_>, odf: bool) -> String {
    let mut output = String::new();
    for descendant in node.descendants() {
        if descendant.is_element() {
            match descendant.tag_name().name() {
                "tab" => output.push('\t'),
                "br" | "cr" | "line-break" => output.push('\n'),
                "s" if odf => {
                    output.push_str(&" ".repeat(integer(attr(descendant, "c"), 1).clamp(1, 100)))
                }
                _ => {}
            }
        } else if descendant.is_text()
            && (odf
                || descendant
                    .parent()
                    .is_some_and(|p| p.tag_name().name() == "t"))
        {
            output.push_str(descendant.text().unwrap_or(""));
        }
        if output.len() >= MAX_CHARS * 4 {
            break;
        }
    }
    output
}

pub(super) struct TextBuffer {
    pub text: String,
    pub truncated: bool,
    count: usize,
}
impl TextBuffer {
    pub(super) fn new() -> Self {
        Self {
            text: String::new(),
            truncated: false,
            count: 0,
        }
    }
    pub(super) fn push(&mut self, value: &str) {
        let remaining = MAX_CHARS.saturating_sub(self.count);
        if let Some((end, _)) = value.char_indices().nth(remaining) {
            self.text.push_str(&value[..end]);
            self.count = MAX_CHARS;
            self.truncated = true;
        } else {
            self.text.push_str(value);
            self.count += value.chars().count();
        }
    }
    pub(super) fn line(&mut self, value: &str) {
        self.push(value);
        // Final formatting is trimmed from the payload and does not itself
        // mean that any content was omitted.
        if self.count < MAX_CHARS {
            self.text.push('\n');
            self.count += 1;
        }
    }
    // Call only at the start of the next paragraph, slide or chapter.
    pub(super) fn omit_if_full(&mut self) -> bool {
        let full = self.count >= MAX_CHARS;
        self.truncated |= full;
        full
    }
    pub(super) fn field(&mut self, name: &str, value: &str) {
        if !value.trim().is_empty() {
            self.line(&format!("{name}: {}", value.trim()));
        }
    }
}
