use super::{common::*, text_payload};
use crate::{Result, WorkerError};
use std::io::Read;
use std::path::Path;

pub(super) fn read(path: &Path, source: bool) -> Result<serde_json::Value> {
    let limit = 2 * 1024 * 1024;
    let ext = extension(path);
    let (bytes, mut truncated) = if source && matches!(ext.as_str(), "3mf" | "fcstd") {
        let mut package = Package::open(path)?;
        let expected = if ext == "3mf" {
            "3D/3dmodel.model"
        } else {
            "Document.xml"
        };
        let name = package
            .names()
            .into_iter()
            .find(|s| s.eq_ignore_ascii_case(expected))
            .ok_or_else(invalid)?;
        let bytes = package.bytes(&name, MAX_XML)?;
        (
            bytes.iter().take(limit).copied().collect::<Vec<_>>(),
            bytes.len() > limit,
        )
    } else if source && ext == "svgz" {
        let file = std::fs::File::open(path)?;
        let mut decoder = flate2::read::GzDecoder::new(file);
        let mut bytes = Vec::new();
        decoder
            .by_ref()
            .take(limit as u64 + 1)
            .read_to_end(&mut bytes)?;
        let truncated = bytes.len() > limit;
        bytes.truncate(limit);
        (bytes, truncated)
    } else {
        read_file(path, limit)?
    };
    let mut text = decode(&bytes);
    if text
        .chars()
        .any(|c| c == '\0' || c.is_control() && !matches!(c, '\n' | '\r' | '\t' | '\x0C'))
    {
        return Err(WorkerError::Unsupported(
            "Binary source is not readable text",
        ));
    }
    let mut summary = if source {
        "Исходный текст".to_owned()
    } else {
        "Текст".to_owned()
    };
    if !source && matches!(ext.as_str(), "json" | "jsonl" | "ndjson") && ext == "json" {
        if let Ok(value) = serde_json::from_str::<serde_json::Value>(&text) {
            text = serde_json::to_string_pretty(&value).map_err(|_| invalid())?;
            summary = "JSON · форматированный текст".to_owned();
        } else {
            summary = "JSON · исходный текст — ошибка формата".to_owned();
        }
    } else if !source && matches!(ext.as_str(), "xml" | "xsd" | "xsl" | "xslt" | "svg") {
        // Validate depth/DTD before formatting. Unsafe or malformed plain XML
        // remains raw source rather than becoming an executable document.
        if xml(&text).is_ok() {
            let mut reader = quick_xml::Reader::from_str(&text);
            let mut writer = quick_xml::Writer::new_with_indent(Vec::new(), b' ', 2);
            loop {
                let event = reader.read_event().map_err(|_| invalid())?;
                if matches!(event, quick_xml::events::Event::Eof) {
                    break;
                }
                writer.write_event(event).map_err(|_| invalid())?;
            }
            text = String::from_utf8(writer.into_inner()).map_err(|_| invalid())?;
            summary = "XML · форматированный текст".to_owned();
        } else {
            summary = "XML · исходный текст — ошибка формата".to_owned();
        }
    }
    if text.chars().count() > limit {
        text = text.chars().take(limit).collect();
        truncated = true;
    }
    if truncated {
        summary.push_str(" · показаны первые 2 МиБ");
    }
    Ok(text_payload(path, text, summary, truncated, true))
}

pub(super) fn table(path: &Path) -> Result<serde_json::Value> {
    let (bytes, mut truncated) = read_file(path, 2 * 1024 * 1024)?;
    let text = decode(&bytes);
    let delimiter = if extension(path) == "tsv" {
        '\t'
    } else {
        detect_delimiter(&text)
    };
    let mut records: Vec<Vec<String>> = Vec::new();
    let mut fields = Vec::new();
    let mut field = String::new();
    let mut quoted = false;
    let mut started = false;
    let chars: Vec<_> = text.chars().collect();
    let mut index = 0;
    while index < chars.len() && records.len() < 301 {
        let c = chars[index];
        started = true;
        if c == '"' && (quoted || field.is_empty()) {
            if quoted && index + 1 < chars.len() && chars[index + 1] == '"' {
                if field.len() < 4096 {
                    field.push('"');
                } else {
                    truncated = true;
                }
                index += 1;
            } else {
                quoted = !quoted;
            }
        } else if !quoted && c == delimiter {
            if fields.len() < 50 {
                fields.push(std::mem::take(&mut field));
            } else {
                field.clear();
                truncated = true;
            }
        } else if !quoted && matches!(c, '\r' | '\n') {
            if c == '\r' && index + 1 < chars.len() && chars[index + 1] == '\n' {
                index += 1;
            }
            if fields.len() < 50 {
                fields.push(std::mem::take(&mut field));
            } else {
                field.clear();
                truncated = true;
            }
            records.push(std::mem::take(&mut fields));
            started = false;
        } else if field.len() < 4096 {
            field.push(c);
        } else {
            truncated = true;
        }
        index += 1;
    }
    if records.len() < 301 && (started || !fields.is_empty() || !field.is_empty()) {
        if fields.len() < 50 {
            fields.push(field);
        } else {
            truncated = true;
        }
        records.push(fields);
    }
    if index < chars.len() {
        truncated = true;
    }
    let width = records.iter().map(Vec::len).max().unwrap_or(0);
    let columns: Vec<_> = (0..width)
        .map(|i| {
            records
                .first()
                .and_then(|row| row.get(i))
                .filter(|v| !v.trim().is_empty())
                .cloned()
                .unwrap_or_else(|| format!("Столбец {}", i + 1))
        })
        .collect();
    let rows: Vec<Vec<String>> = records
        .into_iter()
        .skip(1)
        .map(|mut row| {
            row.resize(width, String::new());
            row
        })
        .collect();
    let mut summary = format!("Строк: {} · столбцов: {}", rows.len(), columns.len());
    if truncated {
        summary.push_str(" · показана часть таблицы");
    }
    Ok(serde_json::json!({"Columns":columns,"Rows":rows,"Summary":summary,"IsTruncated":truncated}))
}
fn detect_delimiter(text: &str) -> char {
    let candidates = [',', ';', '\t', '|'];
    let mut counts = [0usize; 4];
    let mut quoted = false;
    let mut lines = 0;
    for c in text.chars().take(8192) {
        if c == '"' {
            quoted = !quoted;
            continue;
        }
        if quoted {
            continue;
        }
        if c == '\n' {
            lines += 1;
            if lines >= 8 {
                break;
            }
        }
        for (i, candidate) in candidates.iter().enumerate() {
            if c == *candidate {
                counts[i] += 1;
            }
        }
    }
    let index = counts
        .iter()
        .enumerate()
        .max_by_key(|(i, count)| (**count, 4 - *i))
        .map(|(i, _)| i)
        .unwrap_or(0);
    candidates[index]
}
