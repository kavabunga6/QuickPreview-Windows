use super::{common::*, text_payload};
use crate::{Result, WorkerError};
use mailparse::MailHeaderMap;
use std::io::Read;
use std::path::Path;

pub(super) fn read(path: &Path) -> Result<serde_json::Value> {
    let ext = extension(path);
    let mut output = TextBuffer::new();
    let summary = match ext.as_str() {
        "epub" => {
            let count = epub(path, &mut output)?;
            format!("EPUB · глав в предпросмотре: {count}")
        }
        "eml" => {
            let count = eml(path, &mut output)?;
            format!("Письмо EML · вложений: {count}")
        }
        "msg" => {
            let count = msg(path, &mut output)?;
            format!("Письмо MSG · вложений: {count}")
        }
        "rtf" => {
            rtf(path, &mut output)?;
            "RTF · текст документа".to_owned()
        }
        "ics" | "ifb" => {
            let count = cards(path, &mut output, true)?;
            format!("Календарь · записей: {count}")
        }
        "vcf" | "vcard" => {
            let count = cards(path, &mut output, false)?;
            format!("Контакты · записей: {count}")
        }
        _ => return Err(WorkerError::Unsupported("Unsupported document")),
    };
    if output.text.trim().is_empty() {
        output.line("В документе нет доступного текста.");
    }
    Ok(text_payload(
        path,
        output.text.trim().to_owned(),
        summary.to_owned(),
        output.truncated,
        false,
    ))
}

// Decode exactly once. A URI escape may encode a filename character, but
// never a separator, scheme, control character or navigation segment.
fn epub_path(owner: &str, href: &str) -> Result<String> {
    let path = href.split('#').next().unwrap_or("");
    if path.is_empty() || path.starts_with("//") || path.contains('?') {
        return Err(invalid());
    }
    let mut decoded = Vec::new();
    for segment in path.split('/') {
        let mut bytes = segment.bytes();
        let mut part = Vec::with_capacity(segment.len());
        while let Some(b) = bytes.next() {
            if b == b'%' {
                let mut digit = || (bytes.next()? as char).to_digit(16);
                let high = digit().ok_or_else(invalid)?;
                let low = digit().ok_or_else(invalid)?;
                part.push((high * 16 + low) as u8);
            } else {
                part.push(b);
            }
        }
        let part = String::from_utf8(part).map_err(|_| invalid())?;
        if part.contains(['/', '\\', ':'])
            || part.chars().any(char::is_control)
            || (part != segment && matches!(part.as_str(), "." | ".."))
        {
            return Err(invalid());
        }
        decoded.push(part);
    }
    resolve(owner, &decoded.join("/"))
}

fn epub(path: &Path, output: &mut TextBuffer) -> Result<usize> {
    let mut package = Package::open(path)?;
    let container = package.read("META-INF/container.xml")?;
    let doc = xml(&container)?;
    let root = doc
        .descendants()
        .find(|n| n.is_element() && n.tag_name().name() == "rootfile")
        .ok_or_else(invalid)?;
    let main = epub_path("", attr(root, "full-path"))?;
    let text = package.read(&main)?;
    let document = xml(&text)?;
    let mut parts = std::collections::HashMap::new();
    for item in document
        .descendants()
        .filter(|n| n.is_element() && n.tag_name().name() == "item")
    {
        if matches!(
            attr(item, "media-type"),
            "application/xhtml+xml" | "text/html"
        ) {
            if let Ok(part) = epub_path(&main, attr(item, "href")) {
                if package.contains(&part) {
                    parts.insert(attr(item, "id").to_owned(), part);
                }
            }
        }
    }
    for (name, label) in [
        ("title", "Название"),
        ("creator", "Автор"),
        ("language", "Язык"),
    ] {
        if let Some(node) = document
            .descendants()
            .find(|n| n.is_element() && n.tag_name().name() == name)
        {
            output.field(label, &descendants_text(node));
        }
    }
    let mut count = 0;
    for item in document
        .descendants()
        .filter(|n| n.is_element() && n.tag_name().name() == "itemref")
    {
        if attr(item, "linear") == "no" {
            continue;
        }
        let Some(part) = parts.get(attr(item, "idref")) else {
            output.truncated = true;
            continue;
        };
        if count >= 100 || output.omit_if_full() {
            output.truncated = true;
            break;
        }
        count += 1;
        let text = package.read(part)?;
        output.line(&format!("Глава {count}"));
        append_html(&text, output);
        output.line("");
        output.line("");
    }
    if count == 0 {
        return Err(WorkerError::Unsupported(
            "EPUB has no readable local chapters",
        ));
    }
    Ok(count)
}
fn eml(path: &Path, output: &mut TextBuffer) -> Result<usize> {
    let (bytes, truncated) = read_file(path, 64 * 1024 * 1024)?;
    if truncated {
        return Err(WorkerError::Invalid(
            "Письмо слишком большое для предпросмотра.",
        ));
    }
    let message = mailparse::parse_mail(&bytes).map_err(|_| invalid())?;
    for (name, key) in [
        ("Тема", "Subject"),
        ("От", "From"),
        ("Кому", "To"),
        ("Копия", "Cc"),
        ("Дата", "Date"),
    ] {
        output.field(
            name,
            &message.headers.get_first_value(key).unwrap_or_default(),
        );
    }
    output.line("");
    fn body(
        mail: &mailparse::ParsedMail<'_>,
        depth: usize,
        output: &mut TextBuffer,
    ) -> Result<bool> {
        if depth > 32 {
            return Err(WorkerError::Invalid(
                "Письмо содержит слишком много вложенных MIME-частей.",
            ));
        }
        if mail.subparts.is_empty() {
            let disposition = mail.get_content_disposition();
            if disposition.disposition == mailparse::DispositionType::Attachment {
                return Ok(false);
            }
            if mail.ctype.mimetype == "text/plain" {
                let text = mail.get_body().map_err(|_| invalid())?;
                output.push(&text);
                return Ok(true);
            }
            return Ok(false);
        }
        for child in &mail.subparts {
            if body(child, depth + 1, output)? {
                return Ok(true);
            }
        }
        Ok(false)
    }
    if !body(&message, 0, output)? {
        fn html(mail: &mailparse::ParsedMail<'_>, depth: usize) -> Result<Option<String>> {
            if depth > 32 {
                return Err(invalid());
            }
            if mail.get_content_disposition().disposition == mailparse::DispositionType::Attachment
            {
                return Ok(None);
            }
            if mail.ctype.mimetype == "text/html" {
                return Ok(Some(mail.get_body().map_err(|_| invalid())?));
            }
            for child in &mail.subparts {
                if let Some(value) = html(child, depth + 1)? {
                    return Ok(Some(value));
                }
            }
            Ok(None)
        }
        if let Some(text) = html(&message, 0)? {
            append_html(&text, output);
        }
    }
    let mut count = 0;
    for part in message.parts() {
        let disposition = part.get_content_disposition();
        if disposition.disposition != mailparse::DispositionType::Attachment {
            continue;
        }
        count += 1;
        if count > 200 {
            output.truncated = true;
            break;
        }
        if count == 1 {
            output.line("\nВложения:");
        }
        let name = disposition
            .params
            .get("filename")
            .or_else(|| part.ctype.params.get("name"))
            .map(String::as_str)
            .unwrap_or("Без имени");
        output.line(&format!(
            "  • {}  ({})",
            one_line(name),
            part.ctype.mimetype
        ));
    }
    Ok(count)
}
fn one_line(value: &str) -> String {
    value.replace(['\r', '\n'], " ")
}
fn msg(path: &Path, output: &mut TextBuffer) -> Result<usize> {
    if std::fs::metadata(path)?.len() > 64 * 1024 * 1024 {
        return Err(invalid());
    }
    let mut compound =
        cfb::CompoundFile::open(std::fs::File::open(path)?).map_err(|_| invalid())?;
    fn value(
        compound: &mut cfb::CompoundFile<std::fs::File>,
        base: &str,
        tag: &str,
    ) -> Result<Option<String>> {
        for (suffix, unicode) in [("001F", true), ("001E", false)] {
            let name = format!("{base}/__substg1.0_{tag}{suffix}");
            if let Ok(stream) = compound.open_stream(&name) {
                if stream.len() > 8 * 1024 * 1024 {
                    return Err(invalid());
                }
                let mut bytes = Vec::new();
                stream.take(8 * 1024 * 1024 + 1).read_to_end(&mut bytes)?;
                let text = if unicode {
                    let mut b = vec![0xff, 0xfe];
                    b.extend(bytes);
                    decode(&b)
                } else {
                    decode(&bytes)
                };
                return Ok(Some(text.trim_end_matches('\0').to_owned()));
            }
        }
        Ok(None)
    }
    for (name, tag) in [
        ("Тема", "0037"),
        ("От", "0C1A"),
        ("Кому", "0E04"),
        ("Копия", "0E03"),
    ] {
        if let Some(text) = value(&mut compound, "", tag)? {
            output.field(name, &text);
        }
    }
    output.line("");
    let mut has_body = false;
    if let Some(text) = value(&mut compound, "", "1000")? {
        output.push(&text);
        has_body = true;
    }
    if !has_body {
        if let Ok(stream) = compound.open_stream("/__substg1.0_10130102") {
            if stream.len() > 8 * 1024 * 1024 {
                return Err(invalid());
            }
            let mut bytes = Vec::new();
            stream.take(8 * 1024 * 1024 + 1).read_to_end(&mut bytes)?;
            append_html(&decode(&bytes), output);
            has_body = true;
        }
    }
    if !has_body {
        return Err(WorkerError::Unsupported(
            "MSG body requires compressed RTF or unsupported encoding",
        ));
    }
    let attachments: Vec<_> = compound
        .read_root_storage()
        .filter(|e| e.is_storage() && e.name().starts_with("__attach_version1.0_"))
        .take(201)
        .map(|e| e.path().to_string_lossy().into_owned())
        .collect();
    if !attachments.is_empty() {
        output.line("\nВложения:");
    }
    for base in attachments.iter().take(200) {
        let name = value(&mut compound, base, "3707")?
            .or(value(&mut compound, base, "3704")?)
            .unwrap_or_else(|| "Без имени".to_owned());
        output.line(&format!("  • {}", one_line(&name)));
    }
    if attachments.len() > 200 {
        output.truncated = true;
    }
    Ok(attachments.len())
}
fn cards(path: &Path, output: &mut TextBuffer, calendar: bool) -> Result<usize> {
    let (bytes, truncated) = read_file(path, 8 * 1024 * 1024)?;
    output.truncated = truncated;
    let text = decode(&bytes);
    let mut lines: Vec<String> = Vec::new();
    for line in text.lines() {
        if let Some(previous) = lines.last_mut() {
            if line.starts_with([' ', '\t']) {
                previous.push_str(&line[1..]);
                continue;
            }
            if previous.ends_with('=')
                && previous
                    .split(':')
                    .next()
                    .unwrap_or("")
                    .to_ascii_uppercase()
                    .contains("ENCODING=QUOTED-PRINTABLE")
            {
                previous.pop();
                previous.push_str(line);
                continue;
            }
        }
        if lines.len() >= 100_000 {
            output.truncated = true;
            break;
        }
        lines.push(line.to_owned());
    }
    let mut records = 0;
    let mut depth = 0usize;
    let mut shown = 0;
    for line in lines {
        let mut quoted = false;
        let Some(separator) = line.char_indices().find_map(|(i, c)| {
            if c == '"' {
                quoted = !quoted;
            }
            if c == ':' && !quoted {
                Some(i)
            } else {
                None
            }
        }) else {
            continue;
        };
        let key = &line[..separator];
        let value = &line[separator + 1..];
        let parameters: Vec<_> = key.split(';').collect();
        let name = parameters[0]
            .rsplit('.')
            .next()
            .unwrap_or("")
            .to_ascii_uppercase();
        if name == "BEGIN" {
            if matches!(
                value,
                "VEVENT" | "VTODO" | "VJOURNAL" | "VFREEBUSY" | "VCARD"
            ) && depth == 0
            {
                records += 1;
                if records > 200 {
                    output.truncated = true;
                    break;
                }
                depth = 1;
                output.line(&format!(
                    "{} {records}",
                    if calendar {
                        "Событие"
                    } else {
                        "Контакт"
                    }
                ));
            } else if depth > 0 {
                depth = depth.saturating_add(1);
            }
            continue;
        }
        if name == "END" {
            if depth > 0 {
                depth -= 1;
                if depth == 0 {
                    output.line("");
                }
            }
            continue;
        }
        if depth != 1 {
            continue;
        }
        let label = if calendar {
            match name.as_str() {
                "SUMMARY" => "Название",
                "DTSTART" => "Начало",
                "DTEND" => "Окончание",
                "DUE" => "Срок",
                "DESCRIPTION" => "Описание",
                "LOCATION" => "Место",
                "ORGANIZER" => "Организатор",
                "ATTENDEE" => "Участник",
                "STATUS" => "Статус",
                "RRULE" => "Повторение",
                "URL" => "Ссылка",
                "CATEGORIES" => "Категории",
                "TRANSP" => "Занятость",
                "PRIORITY" => "Приоритет",
                "PERCENT-COMPLETE" => "Выполнено, %",
                _ => continue,
            }
        } else {
            match name.as_str() {
                "FN" => "Имя",
                "N" => "ФИО",
                "NICKNAME" => "Псевдоним",
                "ORG" => "Организация",
                "TITLE" => "Должность",
                "ROLE" => "Роль",
                "EMAIL" => "Почта",
                "TEL" => "Телефон",
                "ADR" => "Адрес",
                "URL" => "Сайт",
                "BDAY" => "День рождения",
                "NOTE" => "Заметка",
                "CATEGORIES" => "Категории",
                _ => continue,
            }
        };
        let mut value = value.to_owned();
        if parameters
            .iter()
            .any(|p| p.eq_ignore_ascii_case("ENCODING=QUOTED-PRINTABLE"))
        {
            let charset = parameters
                .iter()
                .find_map(|p| {
                    p.split_once('=')
                        .filter(|(k, _)| k.eq_ignore_ascii_case("CHARSET"))
                        .map(|(_, v)| v.trim_matches('"'))
                })
                .unwrap_or("utf-8");
            value = quoted_printable(&value, charset);
        } else if parameters.iter().any(|p| {
            p.eq_ignore_ascii_case("ENCODING=B") || p.eq_ignore_ascii_case("ENCODING=BASE64")
        }) {
            let Some(bytes) = base64(&value) else {
                continue;
            };
            value = String::from_utf8_lossy(&bytes).into_owned();
        }
        let value =
            if calendar && matches!(name.as_str(), "DTSTART" | "DTEND" | "DUE" | "COMPLETED") {
                calendar_date(&value, &parameters)
            } else {
                unescape_card(&value, matches!(name.as_str(), "N" | "ADR" | "ORG"))
            };
        if shown >= 15_000 || output.omit_if_full() {
            output.truncated = true;
            break;
        }
        output.field(label, &value);
        shown += 1;
    }
    if records == 0 {
        return Err(invalid());
    }
    Ok(records)
}
fn calendar_date(value: &str, parameters: &[&str]) -> String {
    if let Ok(date) = chrono::NaiveDate::parse_from_str(value, "%Y%m%d") {
        return format!("{} (весь день)", date.format("%Y-%m-%d"));
    }
    let utc = value.ends_with('Z');
    let text = value.trim_end_matches('Z');
    for format in ["%Y%m%dT%H%M%S", "%Y%m%dT%H%M"] {
        if let Ok(date) = chrono::NaiveDateTime::parse_from_str(text, format) {
            let timezone = if utc {
                "UTC"
            } else {
                parameters
                    .iter()
                    .find_map(|p| {
                        p.split_once('=')
                            .filter(|(k, _)| k.eq_ignore_ascii_case("TZID"))
                            .map(|(_, v)| v.trim_matches('"'))
                    })
                    .unwrap_or("")
            };
            return format!(
                "{}{}{}",
                date.format("%Y-%m-%d %H:%M"),
                if timezone.is_empty() { "" } else { " " },
                timezone
            );
        }
    }
    value.to_owned()
}
fn unescape_card(value: &str, structured: bool) -> String {
    let mut output = String::new();
    let mut chars = value.chars();
    while let Some(c) = chars.next() {
        if c == '\\' {
            if let Some(c) = chars.next() {
                output.push(if matches!(c, 'n' | 'N') { '\n' } else { c });
            }
        } else if c == ';' && structured {
            output.push_str(", ");
        } else {
            output.push(c);
        }
    }
    output
}
fn quoted_printable(value: &str, charset: &str) -> String {
    let bytes = value.as_bytes();
    let mut output = Vec::new();
    let mut at = 0;
    while at < bytes.len() {
        if bytes[at] == b'=' && at + 2 < bytes.len() {
            if let Ok(text) = std::str::from_utf8(&bytes[at + 1..at + 3]) {
                if let Ok(n) = u8::from_str_radix(text, 16) {
                    output.push(n);
                    at += 3;
                    continue;
                }
            }
        }
        output.push(bytes[at]);
        at += 1;
    }
    encoding_rs::Encoding::for_label(charset.as_bytes())
        .unwrap_or(encoding_rs::UTF_8)
        .decode(&output)
        .0
        .into_owned()
}
fn base64(value: &str) -> Option<Vec<u8>> {
    let mut output = Vec::new();
    let mut bits = 0u32;
    let mut count = 0;
    for b in value.bytes() {
        let n = match b {
            b'A'..=b'Z' => b - b'A',
            b'a'..=b'z' => b - b'a' + 26,
            b'0'..=b'9' => b - b'0' + 52,
            b'+' => 62,
            b'/' => 63,
            b'=' => break,
            b' ' | b'\t' | b'\r' | b'\n' => continue,
            _ => return None,
        };
        bits = (bits << 6) | n as u32;
        count += 6;
        if count >= 8 {
            count -= 8;
            output.push((bits >> count) as u8);
        }
    }
    Some(output)
}
fn append_html(html: &str, output: &mut TextBuffer) {
    let mut at = 0;
    let mut suppressed: Vec<String> = Vec::new();
    let bytes = html.as_bytes();
    while at < bytes.len() {
        if bytes[at] == b'<' {
            let Some(end) = html[at..].find('>') else {
                break;
            };
            let tag = html[at + 1..at + end].trim();
            let closing = tag.starts_with('/');
            let name = tag
                .trim_start_matches('/')
                .split_whitespace()
                .next()
                .unwrap_or("")
                .trim_end_matches('/')
                .to_ascii_lowercase();
            if matches!(
                name.as_str(),
                "script" | "style" | "head" | "iframe" | "object" | "noscript" | "template"
            ) {
                if closing {
                    if suppressed.last() == Some(&name) {
                        suppressed.pop();
                    }
                } else if !tag.ends_with('/') && suppressed.len() < 128 {
                    suppressed.push(name.clone());
                }
            } else if suppressed.is_empty()
                && matches!(
                    name.as_str(),
                    "p" | "div"
                        | "br"
                        | "tr"
                        | "li"
                        | "h1"
                        | "h2"
                        | "h3"
                        | "hr"
                        | "pre"
                        | "blockquote"
                )
            {
                output.line("");
                if name == "li" && !closing {
                    output.push("• ");
                }
            }
            at += end + 1;
        } else {
            let end = html[at..].find('<').map(|n| at + n).unwrap_or(html.len());
            if suppressed.is_empty() {
                if output.omit_if_full() {
                    break;
                }
                let decoded = html[at..end]
                    .replace("&nbsp;", " ")
                    .replace("&lt;", "<")
                    .replace("&gt;", ">")
                    .replace("&quot;", "\"")
                    .replace("&apos;", "'")
                    .replace("&amp;", "&");
                output.push(&decoded);
            }
            at = end;
        }
    }
}
fn rtf(path: &Path, output: &mut TextBuffer) -> Result<()> {
    let (bytes, truncated) = read_file(path, 8 * 1024 * 1024)?;
    output.truncated = truncated;
    if !bytes.starts_with(b"{\\rtf") {
        return Err(invalid());
    }
    #[derive(Clone, Copy)]
    struct State {
        skip: bool,
        uc: usize,
        codepage: u16,
    }
    let mut state = State {
        skip: false,
        uc: 1,
        codepage: 1252,
    };
    let mut stack = Vec::new();
    let mut at = 0;
    let mut fallback = 0;
    let mut units = Vec::new();
    fn codepoint(byte: u8, page: u16) -> u16 {
        if byte.is_ascii() {
            return u16::from(byte);
        }
        // Only single-byte encodings are admitted by the control word parser.
        let encoding = match page {
            1251 => encoding_rs::WINDOWS_1251,
            1252 => encoding_rs::WINDOWS_1252,
            _ => unreachable!(),
        };
        encoding
            .decode(&[byte])
            .0
            .encode_utf16()
            .next()
            .unwrap_or(0xfffd)
    }
    while at < bytes.len() && units.len() <= MAX_CHARS {
        let b = bytes[at];
        at += 1;
        match b {
            b'{' => {
                if stack.len() >= 128 {
                    return Err(WorkerError::Invalid(
                        "RTF содержит слишком много вложенных групп.",
                    ));
                }
                stack.push(state);
            }
            b'}' => {
                state = stack.pop().ok_or_else(invalid)?;
            }
            b'\\' => {
                let Some(&symbol) = bytes.get(at) else { break };
                at += 1;
                if matches!(symbol, b'\\' | b'{' | b'}') {
                    if fallback > 0 {
                        fallback -= 1;
                    } else if !state.skip {
                        units.push(symbol as u16);
                    }
                    continue;
                }
                if symbol == b'*' {
                    state.skip = true;
                    continue;
                }
                if symbol == b'\'' {
                    let Some(hex) = bytes.get(at..at + 2) else {
                        return Err(invalid());
                    };
                    at += 2;
                    if fallback > 0 {
                        fallback -= 1;
                    } else if !state.skip {
                        if let Ok(hex) = std::str::from_utf8(hex) {
                            if let Ok(value) = u8::from_str_radix(hex, 16) {
                                units.push(codepoint(value, state.codepage));
                            }
                        }
                    }
                    continue;
                }
                if !symbol.is_ascii_alphabetic() {
                    if !state.skip {
                        match symbol {
                            b'~' => units.push(0xa0),
                            b'_' => units.push(0x2011),
                            _ => {}
                        }
                    }
                    continue;
                }
                let start = at - 1;
                while at < bytes.len() && bytes[at].is_ascii_alphabetic() {
                    at += 1;
                }
                let word = std::str::from_utf8(&bytes[start..at]).map_err(|_| invalid())?;
                let number_start = at;
                if bytes.get(at) == Some(&b'-') {
                    at += 1;
                }
                while at < bytes.len() && bytes[at].is_ascii_digit() {
                    at += 1;
                }
                let number = std::str::from_utf8(&bytes[number_start..at])
                    .ok()
                    .and_then(|s| s.parse::<i32>().ok())
                    .unwrap_or(0);
                if bytes.get(at) == Some(&b' ') {
                    at += 1;
                }
                match word {
                    "fonttbl" | "colortbl" | "stylesheet" | "info" | "pict" | "object"
                    | "header" | "footer" | "fldinst" => state.skip = true,
                    "uc" => state.uc = (number.max(0) as usize).min(16),
                    "ansicpg" if matches!(number, 1251 | 1252) => state.codepage = number as u16,
                    "ansicpg" | "mac" | "pc" | "pca" | "cpg" => {
                        return Err(WorkerError::Unsupported("RTF requires another code page"))
                    }
                    "u" if !state.skip => {
                        units.push(number as u16);
                        fallback = state.uc;
                    }
                    "par" | "line" if !state.skip => units.push(b'\n' as u16),
                    "tab" if !state.skip => units.push(b'\t' as u16),
                    "bin" => {
                        at = at
                            .checked_add(number.max(0) as usize)
                            .filter(|n| *n <= bytes.len())
                            .ok_or_else(invalid)?;
                    }
                    _ => {}
                }
            }
            b'\r' | b'\n' => {}
            _ => {
                if fallback > 0 {
                    fallback -= 1;
                } else if !state.skip {
                    units.push(codepoint(b, state.codepage));
                }
            }
        }
    }
    output.truncated |= at < bytes.len();
    output.push(&String::from_utf16_lossy(&units));
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn epub_resolves_uri_segments_once() {
        let owner = "OEBPS/book.opf";
        assert_eq!(
            epub_path(owner, "Chapter%201.xhtml#sec").unwrap(),
            "OEBPS/Chapter 1.xhtml"
        );
        assert_eq!(
            epub_path(owner, "../%D0%93%2B%2520.xhtml").unwrap(),
            "Г+%20.xhtml"
        );
        for bad in [
            "%2e%2e/x",
            ".%2E/x",
            "a%2fb",
            "a%5cb",
            "a%00b",
            "a%3Ab",
            "a%zz",
            "a%ff",
            "a%",
            "//example",
            "https://example",
            "../../escape",
        ] {
            assert!(epub_path(owner, bad).is_err(), "{bad}");
        }
    }

    #[test]
    fn html_content_after_exact_limit_is_flagged() {
        let mut text = TextBuffer::new();
        append_html(
            &format!("<span>{}</span>", "я".repeat(MAX_CHARS)),
            &mut text,
        );
        assert!(!text.truncated);
        append_html("<p>more</p>", &mut text);
        assert!(text.truncated);
        assert_eq!(text.text.chars().count(), MAX_CHARS);
    }
}
