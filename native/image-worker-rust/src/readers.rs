use crate::{Result, WorkerError};
use std::path::Path;

mod archive;
mod common;
mod document;
mod office;
mod spreadsheet;
mod text;

pub(crate) fn render(kind: &str, path: &Path, out: &Path) -> Result<String> {
    let payload = match kind {
        "archive" => archive::read(path)?,
        "text" | "source" => text::read(path, kind == "source")?,
        "table" => text::table(path)?,
        "office" => office::read(path)?,
        "spreadsheet" => spreadsheet::read(path)?,
        "document" => document::read(path)?,
        _ => return Err(WorkerError::Unsupported("Unsupported reader kind")),
    };
    let summary = payload
        .get("Summary")
        .and_then(|v| v.as_str())
        .unwrap_or("Предпросмотр файла")
        .to_owned();
    let bytes = serde_json::to_vec(&payload)
        .map_err(|_| WorkerError::Invalid("Не удалось подготовить результат предпросмотра."))?;
    if bytes.len() > 16 * 1024 * 1024 {
        return Err(WorkerError::Invalid(
            "Результат предпросмотра превышает предел памяти.",
        ));
    }
    std::fs::write(out.join("payload.json"), bytes)?;
    Ok(summary)
}

fn text_payload(
    path: &Path,
    text: String,
    summary: String,
    truncated: bool,
    monospaced: bool,
) -> serde_json::Value {
    serde_json::json!({
        "Title": path.file_name().unwrap_or_default().to_string_lossy(),
        "Text": text,
        "Summary": summary,
        "IsTruncated": truncated,
        "IsMonospaced": monospaced
    })
}
