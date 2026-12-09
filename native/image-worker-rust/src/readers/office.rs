use super::{common::*, text_payload};
use crate::{Result, WorkerError};
use std::path::Path;

pub(super) fn read(path: &Path) -> Result<serde_json::Value> {
    let ext = extension(path);
    if matches!(ext.as_str(), "doc" | "dot" | "ppt" | "pps" | "pot") {
        return Err(WorkerError::Unsupported(
            "Legacy Office requires installed Windows IFilter",
        ));
    }
    let mut package = Package::open(path)?;
    let mut output = TextBuffer::new();
    let summary = if matches!(ext.as_str(), "docx" | "docm" | "dotx" | "dotm") {
        let main = package.relationship_main("word/document.xml")?;
        let text = package.read(&main)?;
        let document = xml(&text)?;
        for paragraph in document
            .descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "p")
        {
            if paragraph
                .descendants()
                .any(|n| n.is_element() && n.tag_name().name() == "numPr")
            {
                output.push("• ");
            }
            output.line(&inline_text(paragraph, false));
            if output.full() {
                break;
            }
        }
        "Word · текст документа"
    } else if matches!(
        ext.as_str(),
        "pptx" | "pptm" | "ppsx" | "ppsm" | "potx" | "potm"
    ) {
        let main = package.relationship_main("ppt/presentation.xml")?;
        let relations = package.relationships(&main)?;
        let text = package.read(&main)?;
        let document = xml(&text)?;
        let mut index = 0;
        for slide in document
            .descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "sldId")
        {
            if index >= 100 {
                output.truncated = true;
                break;
            }
            let Some((target, kind)) = relations.get(relationship_id(slide)) else {
                continue;
            };
            if !kind.ends_with("/slide") {
                continue;
            }
            index += 1;
            output.line(&format!("Слайд {index}"));
            let part = package.read(target)?;
            let slide_xml = xml(&part)?;
            for paragraph in slide_xml
                .descendants()
                .filter(|n| n.is_element() && n.tag_name().name() == "p")
            {
                output.line(&inline_text(paragraph, false));
                if output.full() {
                    break;
                }
            }
            output.line("");
            if output.full() {
                break;
            }
        }
        "PowerPoint · текст слайдов"
    } else if matches!(ext.as_str(), "odt" | "ott" | "odp" | "otp") {
        if package.contains("META-INF/manifest.xml") {
            let manifest = package.read("META-INF/manifest.xml")?;
            let document = xml(&manifest)?;
            if document
                .descendants()
                .any(|n| n.is_element() && n.tag_name().name() == "encryption-data")
            {
                return Err(WorkerError::Invalid("Документ защищён паролем."));
            }
        }
        let text = package.read("content.xml")?;
        let document = xml(&text)?;
        for paragraph in document
            .descendants()
            .filter(|n| n.is_element() && matches!(n.tag_name().name(), "p" | "h"))
        {
            output.line(&inline_text(paragraph, true));
            if output.full() {
                break;
            }
        }
        "OpenDocument · текст документа"
    } else {
        return Err(WorkerError::Unsupported("Unsupported Office format"));
    };
    if output.truncated {
        output.push("\n… Показана часть документа.");
    }
    Ok(text_payload(
        path,
        output.text.trim().to_owned(),
        summary.to_owned(),
        output.truncated,
        false,
    ))
}
