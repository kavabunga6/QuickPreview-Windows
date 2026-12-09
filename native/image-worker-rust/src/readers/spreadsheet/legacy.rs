use super::*;
use calamine::{Data, Reader, Xls};
use std::io::Read;

struct SheetMeta {
    offset: usize,
    name: String,
    hidden: bool,
}
pub(super) fn read(path: &Path) -> Result<Value> {
    if std::fs::metadata(path)?.len() > 32 * 1024 * 1024 {
        return Err(WorkerError::Invalid(
            "XLS слишком большой для быстрого предпросмотра (более 32 МБ).",
        ));
    }
    let mut compound =
        cfb::CompoundFile::open(std::fs::File::open(path)?).map_err(|_| invalid())?;
    let mut bytes = Vec::new();
    let mut stream = match compound.open_stream("/Workbook") {
        Ok(stream) => stream,
        Err(_) => compound.open_stream("/Book").map_err(|_| invalid())?,
    };
    if stream.len() > 64 * 1024 * 1024 {
        return Err(WorkerError::Unsupported(
            "Legacy workbook stream exceeds native budget",
        ));
    }
    stream
        .by_ref()
        .take(64 * 1024 * 1024 + 1)
        .read_to_end(&mut bytes)?;
    drop(stream);
    drop(compound);
    if bytes.len() < 8 || u16at(&bytes, 0)? != 0x0809 || u16at(&bytes, 4)? != 0x0600 {
        return Err(WorkerError::Unsupported(
            "BIFF version requires the baseline legacy reader",
        ));
    }
    let mut fonts = Vec::new();
    let mut xfs = Vec::new();
    let mut formats = HashMap::new();
    let mut palette = default_palette();
    let mut definitions = Vec::new();
    let mut date1904 = false;
    for (kind, data, _) in Records::new(&bytes, 0) {
        match kind {
            0x000a => break,
            0x002f => return Err(WorkerError::Invalid("Таблица защищена паролем.")),
            0x0022 => date1904 = u16at(data, 0)? != 0,
            0x0031 if fonts.len() < STYLES => {
                if data.len() < 16 {
                    return Err(invalid());
                }
                if fonts.len() == 4 {
                    fonts.push(default_style());
                }
                let name = unicode(data, 15, data[14] as usize)?;
                let mut font = default_style();
                font["FontName"] = json!(if name.is_empty() { "Calibri" } else { &name });
                font["FontSize"] = json!((u16at(data, 0)? as f64 / 20.0).clamp(6.0, 48.0));
                font["Bold"] = json!(u16at(data, 6)? >= 700);
                font["Italic"] = json!(u16at(data, 2)? & 2 != 0);
                font["Underline"] = json!(data[10] != 0);
                font["Foreground"] = json!(palette_color(&palette, u16at(data, 4)? as usize));
                fonts.push(font);
            }
            0x00e0 if xfs.len() < STYLES => xfs.push(data.to_vec()),
            0x041e => {
                if data.len() >= 5 {
                    formats.insert(
                        u16at(data, 0)? as usize,
                        unicode(data, 4, u16at(data, 2)? as usize)?,
                    );
                }
            }
            0x0092 => {
                let count = u16at(data, 0)? as usize;
                for i in 0..count.min(56) {
                    if let Some(rgb) = data.get(2 + i * 4..6 + i * 4) {
                        palette[i + 8] = format!("#{:02X}{:02X}{:02X}", rgb[0], rgb[1], rgb[2]);
                    }
                }
            }
            0x0085 if definitions.len() < 4096 => {
                if data.len() < 8 {
                    return Err(invalid());
                }
                if data[5] == 0 {
                    definitions.push(SheetMeta {
                        offset: u32at(data, 0)? as usize,
                        name: unicode(data, 7, data[6] as usize)?,
                        hidden: data[4] != 0,
                    });
                }
            }
            _ => {}
        }
    }
    // Palette records may follow FONT records, so reapply font color indices.
    let mut font_index = 0;
    for (kind, data, _) in Records::new(&bytes, 0) {
        if kind == 0x000a {
            break;
        }
        if kind == 0x0031 {
            if font_index == 4 {
                font_index += 1;
            }
            if let Some(font) = fonts.get_mut(font_index) {
                font["Foreground"] = json!(palette_color(&palette, u16at(data, 4)? as usize));
            }
            font_index += 1;
        }
    }
    if fonts.is_empty() {
        fonts.push(default_style());
    }
    let mut styles = Vec::new();
    let mut codes = Vec::new();
    let mut generals = Vec::new();
    for xf in &xfs {
        if xf.len() < 20 {
            return Err(WorkerError::Unsupported("Unsupported BIFF XF record"));
        }
        let mut style = fonts
            .get(u16at(xf, 0)? as usize)
            .cloned()
            .unwrap_or_else(default_style);
        let alignment = xf[6];
        let horizontal = alignment & 7;
        let vertical = (alignment >> 4) & 7;
        style["HorizontalAlignment"] = json!(match horizontal {
            2 | 6 => "center",
            3 => "right",
            _ => "left",
        });
        style["VerticalAlignment"] = json!(match vertical {
            0 => "top",
            1 => "center",
            _ => "bottom",
        });
        style["WrapText"] = json!(alignment & 8 != 0);
        let edges = u32at(xf, 10)?;
        for (name, shift) in [
            ("BorderLeft", 0),
            ("BorderRight", 4),
            ("BorderTop", 8),
            ("BorderBottom", 12),
        ] {
            style[name] = json!(border(((edges >> shift) & 15) as u8));
        }
        let pattern = u32at(xf, 14)? >> 26;
        style["Background"] = json!(if pattern == 1 {
            palette_color(&palette, (u16at(xf, 18)? & 127) as usize)
        } else {
            None
        });
        let format = u16at(xf, 2)? as usize;
        codes.push(
            formats
                .get(&format)
                .cloned()
                .unwrap_or_else(|| builtin_format(format).to_owned()),
        );
        generals.push(horizontal == 0);
        styles.push(style);
    }
    if styles.is_empty() {
        styles.push(default_style());
        codes.push("General".into());
        generals.push(true);
    }
    let mut numeric_styles = vec![None; styles.len()];
    let mut budget = Budget::new();
    let mut workbook: Xls<_> = calamine::open_workbook(path)
        .map_err(|_| WorkerError::Unsupported("Unsupported BIFF cached values"))?;
    let mut sheets = Vec::new();
    if definitions.len() > SHEETS {
        budget.truncated = true;
    }
    for definition in definitions.into_iter().take(SHEETS) {
        if budget.cells >= CELLS || budget.chars >= MAX_CHARS {
            budget.truncated = true;
            break;
        }
        let range = workbook
            .worksheet_range(&definition.name)
            .map_err(|_| WorkerError::Unsupported("Unsupported BIFF worksheet"))?;
        let mut cell_styles = HashMap::new();
        let mut columns = HashMap::new();
        let mut row_meta = HashMap::new();
        let mut references = Vec::new();
        let mut truncated = false;
        let mut last_row = range.end().map(|p| p.0 as usize).unwrap_or(0);
        let mut last_col = range.end().map(|p| p.1 as usize).unwrap_or(0);
        if last_row >= ROWS || last_col >= COLS {
            truncated = true;
        }
        last_row = last_row.min(ROWS - 1);
        last_col = last_col.min(COLS - 1);
        for (kind, data, _) in Records::new(&bytes, definition.offset) {
            if kind == 0x000a {
                break;
            }
            match kind {
                0x0203 | 0x0204 | 0x0205 | 0x0006 | 0x027e | 0x00fd | 0x0201 => {
                    if data.len() >= 6 {
                        let row = u16at(data, 0)? as usize;
                        let col = u16at(data, 2)? as usize;
                        if row < ROWS && col < COLS {
                            cell_styles.insert((row, col), u16at(data, 4)? as usize);
                            last_row = last_row.max(row);
                            last_col = last_col.max(col);
                        }
                    }
                }
                0x00bd => {
                    if data.len() < 6 {
                        return Err(invalid());
                    }
                    let row = u16at(data, 0)? as usize;
                    let start = u16at(data, 2)? as usize;
                    let end = u16at(data, data.len() - 2)? as usize;
                    if row < ROWS {
                        for col in start..=end.min(COLS - 1) {
                            let at = 4 + (col - start) * 6;
                            cell_styles.insert((row, col), u16at(data, at)? as usize);
                            last_row = last_row.max(row);
                            last_col = last_col.max(col);
                        }
                    }
                }
                0x00be => {
                    if data.len() < 6 {
                        return Err(invalid());
                    }
                    let row = u16at(data, 0)? as usize;
                    let start = u16at(data, 2)? as usize;
                    let end = u16at(data, data.len() - 2)? as usize;
                    if row < ROWS {
                        for col in start..=end.min(COLS - 1) {
                            cell_styles
                                .insert((row, col), u16at(data, 4 + (col - start) * 2)? as usize);
                            last_row = last_row.max(row);
                            last_col = last_col.max(col);
                        }
                    }
                }
                0x007d if data.len() >= 10 => {
                    let start = u16at(data, 0)? as usize;
                    let end = (u16at(data, 2)? as usize).min(COLS - 1);
                    let width = column_width(u16at(data, 4)? as f64 / 256.0);
                    let hidden = u16at(data, 8)? & 1 != 0;
                    for col in start..=end {
                        columns.insert(col, json!({"Index":col,"Width":width,"Hidden":hidden}));
                    }
                }
                0x0208 if data.len() >= 14 => {
                    let row = u16at(data, 0)? as usize;
                    let height =
                        ((u16at(data, 6)? & 0x7fff) as f64 / 20.0 * 96.0 / 72.0).clamp(12.0, 400.0);
                    row_meta.insert(row, (height, u16at(data, 12)? & 0x20 != 0));
                }
                0x00e5 => {
                    let count = u16at(data, 0)? as usize;
                    for i in 0..count.min(4096) {
                        let at = 2 + i * 8;
                        references.push(format!(
                            "{}:{}",
                            cell_address(u16at(data, at)? as usize, u16at(data, at + 4)? as usize),
                            cell_address(
                                u16at(data, at + 2)? as usize,
                                u16at(data, at + 6)? as usize
                            )
                        ));
                    }
                }
                _ => {}
            }
        }
        let merged = merges(references.into_iter(), &mut truncated);
        for merge in &merged {
            last_row = last_row.max(
                merge["Row"].as_u64().unwrap_or(0) as usize
                    + merge["RowSpan"].as_u64().unwrap_or(1) as usize
                    - 1,
            );
            last_col = last_col.max(
                merge["Column"].as_u64().unwrap_or(0) as usize
                    + merge["ColumnSpan"].as_u64().unwrap_or(1) as usize
                    - 1,
            );
        }
        let mut rows = Vec::new();
        for row in 0..=last_row {
            let mut cells = Vec::new();
            for col in 0..=last_col {
                if !budget.take() {
                    truncated = true;
                    break;
                }
                let mut style = cell_styles.get(&(row, col)).copied().unwrap_or(0);
                if style >= codes.len() {
                    style = 0;
                }
                let value = range
                    .get_value((row as u32, col as u32))
                    .unwrap_or(&Data::Empty);
                let numeric = match value {
                    Data::Int(n) => Some(*n as f64),
                    Data::Float(n) => Some(*n),
                    Data::DateTime(n) => Some(n.as_f64()),
                    _ => None,
                };
                let text = match value {
                    Data::Empty => String::new(),
                    Data::Bool(v) => if *v { "TRUE" } else { "FALSE" }.to_owned(),
                    _ => value.to_string(),
                };
                let code = codes[style].clone();
                if numeric.is_some() && generals[style] {
                    style = if let Some(index) = numeric_styles[style] {
                        index
                    } else {
                        let original = style;
                        let mut right = styles[style].clone();
                        right["HorizontalAlignment"] = json!("right");
                        let index = styles.iter().position(|s| s == &right).unwrap_or_else(|| {
                            if styles.len() < STYLES {
                                styles.push(right);
                                styles.len() - 1
                            } else {
                                original
                            }
                        });
                        numeric_styles[original] = Some(index);
                        index
                    };
                }
                let mut cell = json!({"Column":col,"Text":budget.text(&text),"StyleIndex":style});
                if let Some(raw) = numeric.filter(|n| n.is_finite()) {
                    cell["RawValueKind"] = json!("number");
                    cell["RawValue"] = json!(raw);
                    cell["FormatCode"] = json!(code);
                    cell["Date1904"] = json!(date1904);
                }
                cells.push(cell);
            }
            let (height, hidden) = row_meta.get(&row).copied().unwrap_or((20.0, false));
            rows.push(json!({"Index":row,"Height":height,"Hidden":hidden,"Cells":cells}));
            if budget.cells >= CELLS || budget.chars >= MAX_CHARS {
                truncated = true;
                break;
            }
        }
        let cols: Vec<_> = (0..=last_col)
            .map(|i| {
                columns
                    .remove(&i)
                    .unwrap_or_else(|| json!({"Index":i,"Width":64,"Hidden":false}))
            })
            .collect();
        budget.truncated |= truncated;
        sheets.push(json!({"Name":sheet_name(&definition.name,sheets.len()),"Columns":cols,"Rows":rows,"Merges":merged,"IsTruncated":truncated||budget.truncated,"Hidden":definition.hidden}));
    }
    finish(sheets, styles, "Excel", budget.truncated)
}
struct Records<'a> {
    bytes: &'a [u8],
    at: usize,
    count: usize,
}
impl<'a> Records<'a> {
    fn new(bytes: &'a [u8], at: usize) -> Self {
        Self {
            bytes,
            at,
            count: 0,
        }
    }
}
impl<'a> Iterator for Records<'a> {
    type Item = (u16, &'a [u8], usize);
    fn next(&mut self) -> Option<Self::Item> {
        if self.count >= 1_000_000 || self.at + 4 > self.bytes.len() {
            return None;
        }
        let start = self.at;
        let kind = u16::from_le_bytes([self.bytes[start], self.bytes[start + 1]]);
        let len = u16::from_le_bytes([self.bytes[start + 2], self.bytes[start + 3]]) as usize;
        self.at = self.at.checked_add(4 + len)?;
        let data = self.bytes.get(start + 4..self.at)?;
        self.count += 1;
        Some((kind, data, start))
    }
}
fn u16at(bytes: &[u8], at: usize) -> Result<u16> {
    let b = bytes.get(at..at + 2).ok_or_else(invalid)?;
    Ok(u16::from_le_bytes([b[0], b[1]]))
}
fn u32at(bytes: &[u8], at: usize) -> Result<u32> {
    let b = bytes.get(at..at + 4).ok_or_else(invalid)?;
    Ok(u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
}
fn unicode(bytes: &[u8], flags_at: usize, count: usize) -> Result<String> {
    let flag = *bytes.get(flags_at).ok_or_else(invalid)?;
    let count = count.min(4096);
    let start = flags_at + 1;
    if flag & 1 != 0 {
        let bytes = bytes.get(start..start + count * 2).ok_or_else(invalid)?;
        Ok(String::from_utf16_lossy(
            &bytes
                .as_chunks::<2>()
                .0
                .iter()
                .map(|b| u16::from_le_bytes([b[0], b[1]]))
                .collect::<Vec<_>>(),
        ))
    } else {
        Ok(bytes
            .get(start..start + count)
            .ok_or_else(invalid)?
            .iter()
            .map(|b| *b as char)
            .collect())
    }
}
fn palette_color(palette: &[String], index: usize) -> Option<String> {
    if index >= 64 {
        None
    } else {
        palette.get(index).cloned()
    }
}
fn default_palette() -> Vec<String> {
    let colors = [
        "000000", "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF", "000000",
        "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF", "800000", "008000",
        "000080", "808000", "800080", "008080", "C0C0C0", "808080", "9999FF", "993366", "FFFFCC",
        "CCFFFF", "660066", "FF8080", "0066CC", "CCCCCC", "000080", "FF00FF", "FFFF00", "00FFFF",
        "800080", "800000", "008080", "0000FF", "00CCFF", "CCFFFF", "CCFFCC", "FFFF99", "99CCFF",
        "FF99CC", "CC99FF", "FFCC99", "3366FF", "33CCCC", "99CC00", "FFCC00", "FF9900", "FF6600",
        "666699", "969696", "003366", "339966", "003300", "333300", "993300", "993366", "333399",
        "333333",
    ];
    colors.iter().map(|c| format!("#{c}")).collect()
}
fn border(value: u8) -> &'static str {
    match value {
        1 => "thin",
        2 | 8 | 10 | 12 | 13 => "medium",
        3 | 9 | 11 => "dashed",
        4 | 7 => "dotted",
        5 => "thick",
        6 => "double",
        _ => "none",
    }
}
