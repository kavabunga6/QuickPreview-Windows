use super::common::*;
use crate::{Result, WorkerError};
use roxmltree::Node;
use serde_json::{json, Value};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::path::Path;
mod legacy;

const ROWS: usize = 200;
const COLS: usize = 80;
const SHEETS: usize = 30;
const CELLS: usize = 20_000;
const STYLES: usize = 2048;
struct Budget {
    cells: usize,
    chars: usize,
    truncated: bool,
}
impl Budget {
    fn new() -> Self {
        Self {
            cells: 0,
            chars: 0,
            truncated: false,
        }
    }
    fn take(&mut self) -> bool {
        if self.cells >= CELLS {
            self.truncated = true;
            false
        } else {
            self.cells += 1;
            true
        }
    }
    fn text(&mut self, value: &str) -> String {
        bounded_text(value, &mut self.chars, &mut self.truncated)
    }
}
#[derive(Clone)]
struct Xf {
    style: Value,
    format: String,
    general: bool,
}
fn default_style() -> Value {
    json!({"FontName":"Calibri","FontSize":11.0,"Bold":false,"Italic":false,"Underline":false,"Foreground":null,"Background":null,"HorizontalAlignment":"left","VerticalAlignment":"bottom","WrapText":false,"BorderLeft":"none","BorderTop":"none","BorderRight":"none","BorderBottom":"none"})
}
pub(super) fn read(path: &Path) -> Result<Value> {
    if matches!(extension(path).as_str(), "xls" | "xlt") {
        return legacy::read(path);
    }
    let mut package = Package::open(path)?;
    if matches!(extension(path).as_str(), "ods" | "ots") {
        ods(&mut package)
    } else {
        xlsx(&mut package)
    }
}
fn xlsx(package: &mut Package) -> Result<Value> {
    let main = package.relationship_main("xl/workbook.xml")?;
    let relations = package.relationships(&main)?;
    let workbook = package.read(&main)?;
    let document = xml(&workbook)?;
    let date1904 = document.descendants().any(|n| {
        n.is_element() && n.tag_name().name() == "workbookPr" && boolean(attr(n, "date1904"))
    });
    let shared = relations
        .values()
        .find(|(_, kind)| kind.ends_with("/sharedStrings"))
        .map(|(path, _)| path.clone());
    let strings = if let Some(path) = shared {
        let text = package.read(&path)?;
        let doc = xml(&text)?;
        doc.descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "si")
            .map(|item| {
                item.descendants()
                    .filter(|n| {
                        n.is_element()
                            && n.tag_name().name() == "t"
                            && !n
                                .ancestors()
                                .any(|a| a.is_element() && a.tag_name().name() == "rPh")
                    })
                    .map(descendants_text)
                    .collect::<String>()
            })
            .collect::<Vec<_>>()
    } else {
        Vec::new()
    };
    let theme = read_theme(package, &relations)?;
    let style_part = relations
        .values()
        .find(|(_, kind)| kind.ends_with("/styles"))
        .map(|(path, _)| path.clone());
    let formats = if let Some(path) = style_part {
        let text = package.read(&path)?;
        xlsx_styles(&text, &theme)?
    } else {
        vec![Xf {
            style: default_style(),
            format: "General".into(),
            general: true,
        }]
    };
    let mut styles: Vec<_> = formats.iter().map(|xf| xf.style.clone()).collect();
    let mut numeric_style = vec![None; formats.len()];
    let definitions: Vec<_> = document
        .descendants()
        .filter(|n| n.is_element() && n.tag_name().name() == "sheet")
        .collect();
    let mut budget = Budget::new();
    let mut sheets = Vec::new();
    if definitions.len() > SHEETS {
        budget.truncated = true;
    }
    for definition in definitions.into_iter().take(SHEETS) {
        if budget.cells >= CELLS || budget.chars >= MAX_CHARS {
            budget.truncated = true;
            break;
        }
        let Some((part, kind)) = relations.get(relationship_id(definition)) else {
            continue;
        };
        if !kind.ends_with("/worksheet") {
            continue;
        }
        let text = package.read(part)?;
        let sheet = xml(&text)?;
        let mut truncated = false;
        let format = sheet
            .descendants()
            .find(|n| n.is_element() && n.tag_name().name() == "sheetFormatPr");
        let default_width = column_width(number(
            format.map(|n| attr(n, "defaultColWidth")).unwrap_or(""),
            8.43,
        ));
        let default_height = (number(
            format.map(|n| attr(n, "defaultRowHeight")).unwrap_or(""),
            15.0,
        ) * 96.0
            / 72.0)
            .clamp(12.0, 400.0);
        let mut overrides = HashMap::new();
        for col in sheet
            .descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "col")
        {
            let start = integer(attr(col, "min"), 1).saturating_sub(1);
            let end = integer(attr(col, "max"), start + 1)
                .saturating_sub(1)
                .min(COLS - 1);
            for index in start..=end {
                overrides.insert(index,json!({"Index":index,"Width":column_width(number(attr(col,"width"),8.43)),"Hidden":boolean(attr(col,"hidden"))}));
            }
        }
        let mut rows = BTreeMap::new();
        let mut max_row = 0;
        let mut max_col = 0;
        let mut next_row = 0;
        for row in sheet
            .descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "row")
        {
            let index = integer(attr(row, "r"), next_row + 1).saturating_sub(1);
            next_row = index + 1;
            if index >= ROWS {
                truncated = true;
                continue;
            }
            max_row = max_row.max(index);
            let mut cells = Vec::new();
            let mut next_col = 0;
            for cell in row
                .children()
                .filter(|n| n.is_element() && n.tag_name().name() == "c")
            {
                let column = if attr(cell, "r").is_empty() {
                    next_col
                } else {
                    address(attr(cell, "r")).1
                };
                next_col = column.saturating_add(1);
                if column >= COLS {
                    truncated = true;
                    continue;
                }
                if !budget.take() {
                    truncated = true;
                    break;
                }
                let mut style_index = integer(attr(cell, "s"), 0);
                if style_index >= formats.len() {
                    style_index = 0;
                }
                let xf = &formats[style_index];
                let kind = attr(cell, "t");
                let cached = child(cell, "v");
                let mut value = cached.map(descendants_text).unwrap_or_default();
                let numeric = kind.is_empty() || kind == "n";
                let raw = if numeric {
                    value.parse::<f64>().ok().filter(|n| n.is_finite())
                } else {
                    None
                };
                if kind == "s" {
                    value = value
                        .parse::<usize>()
                        .ok()
                        .and_then(|i| strings.get(i))
                        .cloned()
                        .unwrap_or_default();
                } else if kind == "inlineStr" {
                    value = cell
                        .descendants()
                        .filter(|n| n.is_element() && n.tag_name().name() == "t")
                        .map(descendants_text)
                        .collect();
                } else if kind == "b" {
                    value = if value == "1" { "TRUE" } else { "FALSE" }.to_owned();
                }
                if cached.is_none() && value.is_empty() {
                    if let Some(formula) = child(cell, "f") {
                        value = "=".to_owned() + &descendants_text(formula);
                    }
                }
                if numeric && xf.general && !value.is_empty() {
                    style_index = if let Some(existing) = numeric_style[style_index] {
                        existing
                    } else {
                        let original = style_index;
                        let mut style = xf.style.clone();
                        style["HorizontalAlignment"] = json!("right");
                        let found = styles
                            .iter()
                            .position(|item| item == &style)
                            .unwrap_or_else(|| {
                                if styles.len() < STYLES {
                                    styles.push(style);
                                    styles.len() - 1
                                } else {
                                    original
                                }
                            });
                        numeric_style[original] = Some(found);
                        found
                    };
                }
                let mut item =
                    json!({"Column":column,"Text":budget.text(&value),"StyleIndex":style_index});
                if let Some(raw) = raw {
                    item["RawValueKind"] = json!("number");
                    item["RawValue"] = json!(raw);
                    item["FormatCode"] = json!(xf.format);
                    item["Date1904"] = json!(date1904);
                }
                cells.push(item);
                max_col = max_col.max(column);
            }
            rows.insert(index,json!({"Index":index,"Height":(number(attr(row,"ht"),default_height*72.0/96.0)*96.0/72.0).clamp(12.0,400.0),"Hidden":boolean(attr(row,"hidden")),"Cells":cells}));
            if budget.cells >= CELLS || budget.chars >= MAX_CHARS {
                truncated = true;
                break;
            }
        }
        let references = sheet
            .descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "mergeCell")
            .map(|n| attr(n, "ref").to_owned());
        let merges = merges(references, &mut truncated);
        for merge in &merges {
            max_row = max_row.max(
                merge["Row"].as_u64().unwrap_or(0) as usize
                    + merge["RowSpan"].as_u64().unwrap_or(1) as usize
                    - 1,
            );
            max_col = max_col.max(
                merge["Column"].as_u64().unwrap_or(0) as usize
                    + merge["ColumnSpan"].as_u64().unwrap_or(1) as usize
                    - 1,
            );
        }
        let columns: Vec<_> = (0..=max_col.min(COLS - 1))
            .map(|i| {
                overrides
                    .remove(&i)
                    .unwrap_or_else(|| json!({"Index":i,"Width":default_width,"Hidden":false}))
            })
            .collect();
        let all_rows: Vec<_> = (0..=max_row.min(ROWS - 1))
            .map(|i| {
                rows.remove(&i).unwrap_or_else(
                    || json!({"Index":i,"Height":default_height,"Hidden":false,"Cells":[]}),
                )
            })
            .collect();
        budget.truncated |= truncated;
        sheets.push(json!({"Name":sheet_name(attr(definition,"name"),sheets.len()),"Columns":columns,"Rows":all_rows,"Merges":merges,"IsTruncated":truncated||budget.truncated}));
    }
    finish(sheets, styles, "Excel", budget.truncated)
}
fn finish(sheets: Vec<Value>, styles: Vec<Value>, kind: &str, truncated: bool) -> Result<Value> {
    if sheets.is_empty() {
        return Err(WorkerError::Invalid("В таблице нет доступных листов."));
    }
    let summary = format!(
        "{kind} · листов: {} · сохранённые значения ячеек{}",
        sheets.len(),
        if truncated {
            " · показана часть таблицы"
        } else {
            ""
        }
    );
    Ok(json!({"Sheets":sheets,"Styles":styles,"Summary":summary,"IsTruncated":truncated}))
}
fn sheet_name(value: &str, index: usize) -> String {
    if value.is_empty() {
        format!("Лист {}", index + 1)
    } else {
        value.chars().take(120).collect()
    }
}
fn column_width(value: f64) -> f64 {
    (value * 7.0 + 5.0).floor().clamp(24.0, 640.0)
}
fn address(value: &str) -> (usize, usize) {
    let mut col = 0usize;
    let mut row = 0usize;
    for byte in value.bytes() {
        if byte.is_ascii_alphabetic() {
            col = col
                .saturating_mul(26)
                .saturating_add((byte.to_ascii_uppercase() - b'A' + 1) as usize);
        } else if byte.is_ascii_digit() {
            row = row
                .saturating_mul(10)
                .saturating_add((byte - b'0') as usize);
        }
    }
    (row.saturating_sub(1), col.saturating_sub(1))
}
fn merges(references: impl Iterator<Item = String>, truncated: &mut bool) -> Vec<Value> {
    let mut result = Vec::new();
    let mut occupied = HashSet::new();
    for reference in references.take(4097) {
        if result.len() == 4096 {
            *truncated = true;
            break;
        }
        let mut parts = reference.split(':');
        let start = address(parts.next().unwrap_or(""));
        let end = address(parts.next().unwrap_or(&reference));
        if start.0 >= ROWS || start.1 >= COLS || end.0 < start.0 || end.1 < start.1 {
            *truncated = true;
            continue;
        }
        let last = (end.0.min(ROWS - 1), end.1.min(COLS - 1));
        if last != end {
            *truncated = true;
        }
        let cells: Vec<_> = (start.0..=last.0)
            .flat_map(|r| (start.1..=last.1).map(move |c| r * COLS + c))
            .collect();
        if cells.iter().any(|key| occupied.contains(key)) {
            *truncated = true;
            continue;
        }
        occupied.extend(cells);
        if last != start {
            result.push(json!({"Row":start.0,"Column":start.1,"RowSpan":last.0-start.0+1,"ColumnSpan":last.1-start.1+1}));
        }
    }
    result
}
fn xlsx_styles(text: &str, theme: &[String]) -> Result<Vec<Xf>> {
    let doc = xml(text)?;
    let root = doc.root_element();
    let group = |name| {
        child(root, name)
            .map(|n| {
                n.children()
                    .filter(|n| n.is_element())
                    .take(STYLES)
                    .collect::<Vec<_>>()
            })
            .unwrap_or_default()
    };
    let fonts = group("fonts");
    let fills = group("fills");
    let borders = group("borders");
    let mut custom = HashMap::new();
    for item in doc
        .descendants()
        .filter(|n| n.is_element() && n.tag_name().name() == "numFmt")
    {
        custom.insert(
            integer(attr(item, "numFmtId"), 0),
            attr(item, "formatCode").to_owned(),
        );
    }
    let mut result = Vec::new();
    for xf in group("cellXfs") {
        let font = fonts.get(integer(attr(xf, "fontId"), 0)).copied();
        let fill = fills.get(integer(attr(xf, "fillId"), 0)).copied();
        let border = borders.get(integer(attr(xf, "borderId"), 0)).copied();
        let alignment = child(xf, "alignment");
        let font_name = element(font, "name")
            .map(|n| attr(n, "val"))
            .unwrap_or("Calibri");
        let font_name = if font_name.is_empty() || font_name.chars().count() > 64 {
            "Calibri"
        } else {
            font_name
        };
        let pattern = element(fill, "patternFill");
        let horizontal = alignment.map(|n| attr(n, "horizontal")).unwrap_or("");
        let vertical = alignment.map(|n| attr(n, "vertical")).unwrap_or("");
        let border_style = |name| {
            element(border, name)
                .map(|n| match attr(n, "style") {
                    "medium" | "mediumDashDot" | "mediumDashDotDot" | "mediumDashed" => "medium",
                    "thick" => "thick",
                    "double" => "double",
                    "dashed" | "dashDot" | "dashDotDot" | "slantDashDot" => "dashed",
                    "dotted" | "hair" => "dotted",
                    "thin" => "thin",
                    _ => "none",
                })
                .unwrap_or("none")
        };
        let enabled =
            |name| element(font, name).is_some_and(|n| !matches!(attr(n, "val"), "0" | "false"));
        let style = json!({"FontName":font_name,"FontSize":number(element(font,"sz").map(|n|attr(n,"val")).unwrap_or(""),11.0).clamp(6.0,48.0),
            "Bold":enabled("b"),"Italic":enabled("i"),"Underline":element(font,"u").is_some_and(|n|attr(n,"val")!="none"),
            "Foreground":color(element(font,"color"),theme),"Background":if pattern.is_some_and(|n|attr(n,"patternType")=="solid"){color(element(pattern,"fgColor"),theme)}else{None},
            "HorizontalAlignment":match horizontal{"center"|"centerContinuous"=>"center","right"=>"right",_=>"left"},"VerticalAlignment":match vertical{"top"|"center"=>vertical,_=>"bottom"},
            "WrapText":alignment.is_some_and(|n|boolean(attr(n,"wrapText"))),"BorderLeft":border_style("left"),"BorderTop":border_style("top"),"BorderRight":border_style("right"),"BorderBottom":border_style("bottom")});
        let format_id = integer(attr(xf, "numFmtId"), 0);
        result.push(Xf {
            style,
            format: custom
                .get(&format_id)
                .cloned()
                .unwrap_or_else(|| builtin_format(format_id).to_owned()),
            general: horizontal.is_empty() || horizontal == "general",
        });
    }
    if result.is_empty() {
        result.push(Xf {
            style: default_style(),
            format: "General".into(),
            general: true,
        });
    }
    Ok(result)
}
fn builtin_format(id: usize) -> &'static str {
    match id {
        1 => "0",
        2 => "0.00",
        3 => "#,##0",
        4 => "#,##0.00",
        9 => "0%",
        10 => "0.00%",
        11 => "0.00E+00",
        12 => "# ?/?",
        13 => "# ??/??",
        14 => "dd.MM.yyyy",
        15 => "d-mmm-yy",
        16 => "d-mmm",
        17 => "mmm-yy",
        18 => "h:mm AM/PM",
        19 => "h:mm:ss AM/PM",
        20 => "h:mm",
        21 => "h:mm:ss",
        22 => "dd.MM.yyyy h:mm",
        27..=36 | 50..=58 => "dd.MM.yyyy",
        37 | 38 => "#,##0",
        39 | 40 => "#,##0.00",
        45 => "mm:ss",
        46 => "[h]:mm:ss",
        47 => "mm:ss.0",
        _ => "General",
    }
}
fn element<'a, 'input>(parent: Option<Node<'a, 'input>>, name: &str) -> Option<Node<'a, 'input>> {
    parent.and_then(|n| child(n, name))
}
fn read_theme(
    package: &mut Package,
    relations: &HashMap<String, (String, String)>,
) -> Result<Vec<String>> {
    let fallback = [
        "FFFFFF", "000000", "EEECE1", "1F497D", "4F81BD", "C0504D", "9BBB59", "8064A2", "4BACC6",
        "F79646", "0000FF", "800080",
    ]
    .map(str::to_owned)
    .to_vec();
    let Some((part, _)) = relations
        .values()
        .find(|(_, kind)| kind.ends_with("/theme"))
    else {
        return Ok(fallback);
    };
    let text = package.read(part)?;
    let doc = xml(&text)?;
    let Some(scheme) = doc
        .descendants()
        .find(|n| n.is_element() && n.tag_name().name() == "clrScheme")
    else {
        return Ok(fallback);
    };
    let mut colors = Vec::new();
    for name in [
        "lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3", "accent4", "accent5",
        "accent6", "hlink", "folHlink",
    ] {
        let color = child(scheme, name)
            .and_then(|n| n.children().find(|n| n.is_element()))
            .map(|n| {
                if n.tag_name().name() == "sysClr" {
                    attr(n, "lastClr")
                } else {
                    attr(n, "val")
                }
            })
            .unwrap_or("");
        if color.len() != 6 || !color.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Ok(fallback);
        }
        colors.push(color.to_owned());
    }
    Ok(colors)
}
fn color(node: Option<Node<'_, '_>>, theme: &[String]) -> Option<String> {
    let node = node?;
    let mut value = attr(node, "rgb");
    if value.len() == 8 {
        value = &value[2..];
    }
    let palette = [
        "000000", "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF", "000000",
        "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF", "800000", "008000",
        "000080", "808000", "800080", "008080", "C0C0C0", "808080", "9999FF", "993366", "FFFFCC",
        "CCFFFF", "660066", "FF8080", "0066CC", "CCCCCC", "000080", "FF00FF", "FFFF00", "00FFFF",
        "800080", "800000", "008080", "0000FF", "00CCFF", "CCFFFF", "CCFFCC", "FFFF99", "99CCFF",
        "FF99CC", "CC99FF", "FFCC99", "3366FF", "33CCCC", "99CC00", "FFCC00", "FF9900", "FF6600",
        "666699", "969696", "003366", "339966", "003300", "333300", "993300", "993366", "333399",
        "333333",
    ];
    if value.len() != 6 || !value.bytes().all(|b| b.is_ascii_hexdigit()) {
        if let Ok(index) = attr(node, "theme").parse::<usize>() {
            value = theme.get(index)?.as_str();
        } else if let Ok(index) = attr(node, "indexed").parse::<usize>() {
            value = *palette.get(index)?;
        } else {
            return None;
        }
    }
    let tint = number(attr(node, "tint"), 0.0).clamp(-1.0, 1.0);
    let mut output = "#".to_owned();
    for at in [0, 2, 4] {
        let value = u8::from_str_radix(&value[at..at + 2], 16).ok()? as f64;
        let mixed = if tint < 0.0 {
            value * (1.0 + tint)
        } else {
            value * (1.0 - tint) + 255.0 * tint
        };
        output.push_str(&format!(
            "{:02X}",
            mixed.round_ties_even().clamp(0.0, 255.0) as u8
        ));
    }
    Some(output)
}

fn ods(package: &mut Package) -> Result<Value> {
    if package.contains("META-INF/manifest.xml") {
        let manifest = package.read("META-INF/manifest.xml")?;
        let doc = xml(&manifest)?;
        if doc
            .descendants()
            .any(|n| n.is_element() && n.tag_name().name() == "encryption-data")
        {
            return Err(WorkerError::Invalid("Таблица защищена паролем."));
        }
    }
    let content = package.read("content.xml")?;
    let document = xml(&content)?;
    let mut definitions: HashMap<String, (String, HashMap<String, String>)> = HashMap::new();
    let style_xml = if package.contains("styles.xml") {
        Some(package.read("styles.xml")?)
    } else {
        None
    };
    let style_doc = style_xml.as_deref().map(xml).transpose()?;
    for doc in style_doc.iter().chain(std::iter::once(&document)) {
        for node in doc
            .descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "style")
            .take(4096)
        {
            let mut properties = HashMap::new();
            for child in node.children().filter(|n| n.is_element()) {
                for attribute in child.attributes() {
                    properties.insert(attribute.name().to_owned(), attribute.value().to_owned());
                }
            }
            definitions.insert(
                attr(node, "name").to_owned(),
                (attr(node, "parent-style-name").to_owned(), properties),
            );
        }
    }
    let properties = |name: &str| {
        let mut chain = Vec::new();
        let mut visited = HashSet::new();
        let mut name = name;
        while !name.is_empty() && chain.len() < 8 && visited.insert(name.to_owned()) {
            let Some((parent, props)) = definitions.get(name) else {
                break;
            };
            chain.push(props);
            name = parent;
        }
        let mut result = HashMap::new();
        for props in chain.into_iter().rev() {
            result.extend(props.clone());
        }
        result
    };
    let mut styles = vec![default_style()];
    let mut budget = Budget::new();
    let mut sheets = Vec::new();
    let tables: Vec<_> = document
        .descendants()
        .filter(|n| n.is_element() && n.tag_name().name() == "spreadsheet")
        .flat_map(|n| {
            n.children()
                .filter(|n| n.is_element() && n.tag_name().name() == "table")
        })
        .collect();
    if tables.len() > SHEETS {
        budget.truncated = true;
    }
    for table in tables.into_iter().take(SHEETS) {
        if budget.cells >= CELLS || budget.chars >= MAX_CHARS {
            budget.truncated = true;
            break;
        }
        let mut truncated = false;
        let mut columns = Vec::new();
        let mut rows = Vec::new();
        let mut references = Vec::new();
        let mut max_col = 0;
        for column in table
            .descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "table-column")
        {
            let props = properties(attr(column, "style-name"));
            let width = length(
                props.get("column-width").map(String::as_str).unwrap_or(""),
                64.0,
            )
            .clamp(24.0, 640.0);
            let repeat = integer(attr(column, "number-columns-repeated"), 1).clamp(1, COLS);
            for _ in 0..repeat {
                if columns.len() >= COLS {
                    break;
                }
                columns.push(json!({"Index":columns.len(),"Width":width,"Hidden":matches!(attr(column,"visibility"),"collapse"|"filter")}));
            }
        }
        let source_rows: Vec<_> = table
            .descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "table-row")
            .collect();
        for (row_pos, row) in source_rows.iter().copied().enumerate() {
            let elements: Vec<_> = row
                .children()
                .filter(|n| {
                    n.is_element()
                        && matches!(n.tag_name().name(), "table-cell" | "covered-table-cell")
                })
                .collect();
            let repeats = integer(attr(row, "number-rows-repeated"), 1).max(1);
            let blank = elements.iter().all(|n| {
                descendants_text(*n).trim().is_empty()
                    && ["value", "date-value", "formula", "style-name"]
                        .iter()
                        .all(|key| attr(*n, key).is_empty())
            });
            if blank && repeats > ROWS && row_pos + 1 == source_rows.len() {
                continue;
            }
            if rows.len() >= ROWS {
                truncated = true;
                break;
            }
            let props = properties(attr(row, "style-name"));
            let height = length(
                props.get("row-height").map(String::as_str).unwrap_or(""),
                20.0,
            )
            .clamp(12.0, 400.0);
            let count = repeats.min(ROWS - rows.len());
            for _ in 0..count {
                let mut cells = Vec::new();
                let mut column = 0;
                for cell in &elements {
                    let repeat = integer(attr(*cell, "number-columns-repeated"), 1).max(1);
                    let kind = attr(*cell, "value-type");
                    let numeric = matches!(kind, "float" | "currency" | "percentage");
                    let paragraphs: Vec<_> = cell
                        .descendants()
                        .filter(|n| n.is_element() && n.tag_name().name() == "p")
                        .map(|n| inline_text(n, true))
                        .collect();
                    let mut text = paragraphs.join("\n");
                    let displayed = !text.is_empty();
                    if text.is_empty() {
                        text = [
                            "string-value",
                            "date-value",
                            "time-value",
                            "boolean-value",
                            "value",
                        ]
                        .into_iter()
                        .map(|key| attr(*cell, key))
                        .find(|v| !v.is_empty())
                        .unwrap_or("")
                        .to_owned();
                        if text.is_empty() {
                            text = attr(*cell, "formula").to_owned();
                        }
                    }
                    if kind == "date" && !displayed {
                        if let Some(date) = text
                            .get(..10)
                            .and_then(|s| chrono::NaiveDate::parse_from_str(s, "%Y-%m-%d").ok())
                        {
                            text = date.format("%d.%m.%Y").to_string();
                        }
                    }
                    let props = properties(attr(*cell, "style-name"));
                    let style = ods_style(&props, numeric);
                    let style_index = styles
                        .iter()
                        .position(|item| item == &style)
                        .unwrap_or_else(|| {
                            if styles.len() < STYLES {
                                styles.push(style);
                                styles.len() - 1
                            } else {
                                0
                            }
                        });
                    let span_rows = integer(attr(*cell, "number-rows-spanned"), 1).max(1);
                    let span_columns = integer(attr(*cell, "number-columns-spanned"), 1).max(1);
                    for _ in 0..repeat {
                        if column >= COLS {
                            if !text.is_empty() && repeat > COLS {
                                truncated = true;
                            }
                            break;
                        }
                        if !budget.take() {
                            truncated = true;
                            break;
                        }
                        let mut item = json!({"Column":column,"Text":budget.text(&text),"StyleIndex":style_index});
                        if numeric && !displayed {
                            if let Ok(raw) = attr(*cell, "value").parse::<f64>() {
                                if raw.is_finite() {
                                    item["RawValueKind"] = json!("number");
                                    item["RawValue"] = json!(raw);
                                    item["FormatCode"] = json!(if kind == "percentage" {
                                        "0.00%"
                                    } else {
                                        "General"
                                    });
                                    item["Date1904"] = json!(false);
                                }
                            }
                        }
                        cells.push(item);
                        if cell.tag_name().name() != "covered-table-cell"
                            && (span_rows > 1 || span_columns > 1)
                        {
                            references.push(format!(
                                "{}:{}",
                                cell_address(rows.len(), column),
                                cell_address(
                                    rows.len().saturating_add(span_rows - 1),
                                    column.saturating_add(span_columns - 1)
                                )
                            ));
                        }
                        if !text.is_empty()
                            || !attr(*cell, "style-name").is_empty()
                            || span_rows > 1
                            || span_columns > 1
                        {
                            max_col = max_col.max(column);
                        }
                        column += 1;
                    }
                    if column >= COLS || budget.cells >= CELLS {
                        break;
                    }
                }
                rows.push(json!({"Index":rows.len(),"Height":height,"Hidden":matches!(attr(row,"visibility"),"collapse"|"filter"),"Cells":cells}));
                if budget.cells >= CELLS || budget.chars >= MAX_CHARS {
                    truncated = true;
                    break;
                }
            }
            if repeats > count || budget.cells >= CELLS || budget.chars >= MAX_CHARS {
                truncated = true;
                break;
            }
        }
        let merged = merges(references.into_iter(), &mut truncated);
        let mut max_rows = rows.len().max(1);
        for merge in &merged {
            max_col = max_col.max(
                merge["Column"].as_u64().unwrap_or(0) as usize
                    + merge["ColumnSpan"].as_u64().unwrap_or(1) as usize
                    - 1,
            );
            max_rows = max_rows.max(
                merge["Row"].as_u64().unwrap_or(0) as usize
                    + merge["RowSpan"].as_u64().unwrap_or(1) as usize,
            );
        }
        columns.truncate(max_col + 1);
        while columns.len() <= max_col.min(COLS - 1) {
            columns.push(json!({"Index":columns.len(),"Width":64,"Hidden":false}));
        }
        while rows.len() < max_rows.min(ROWS) {
            rows.push(json!({"Index":rows.len(),"Height":20,"Hidden":false,"Cells":[]}));
        }
        budget.truncated |= truncated;
        sheets.push(json!({"Name":sheet_name(attr(table,"name"),sheets.len()),"Columns":columns,"Rows":rows,"Merges":merged,"IsTruncated":truncated||budget.truncated}));
    }
    finish(sheets, styles, "OpenDocument", budget.truncated)
}
fn cell_address(row: usize, column: usize) -> String {
    let mut n = column.min(1_000_000) + 1;
    let mut letters = Vec::new();
    while n > 0 {
        letters.push((b'A' + ((n - 1) % 26) as u8) as char);
        n = (n - 1) / 26;
    }
    format!(
        "{}{}",
        letters.into_iter().rev().collect::<String>(),
        row.min(1_000_000) + 1
    )
}
fn length(text: &str, fallback: f64) -> f64 {
    let end = text
        .find(|c: char| !c.is_ascii_digit() && !matches!(c, '.' | '-' | '+'))
        .unwrap_or(text.len());
    if end == 0 {
        return fallback;
    }
    let value = number(&text[..end], fallback);
    match &text[end..] {
        "pt" => value * 96.0 / 72.0,
        "cm" => value * 96.0 / 2.54,
        "mm" => value * 96.0 / 25.4,
        "in" => value * 96.0,
        "px" | "" => value,
        _ => fallback,
    }
}
fn ods_style(properties: &HashMap<String, String>, numeric: bool) -> Value {
    let get = |key: &str| properties.get(key).map(String::as_str).unwrap_or("");
    let horizontal = get("text-align");
    let vertical = get("vertical-align");
    let hex = |value: &str| {
        if value.len() == 7
            && value.starts_with('#')
            && value[1..].bytes().all(|b| b.is_ascii_hexdigit())
        {
            Some(value.to_ascii_uppercase())
        } else {
            None
        }
    };
    let border = |name: &str| {
        let specific = format!("border-{name}");
        let mut value = get(&specific);
        if value.is_empty() {
            value = get("border");
        }
        if value.is_empty() || value == "none" {
            "none"
        } else if value.contains("double") {
            "double"
        } else if value.contains("dashed") {
            "dashed"
        } else if value.contains("dotted") {
            "dotted"
        } else {
            "thin"
        }
    };
    let font = get("font-name");
    let font = if font.is_empty() || font.chars().count() > 64 {
        "Calibri"
    } else {
        font
    };
    json!({"FontName":font,"FontSize":(length(get("font-size"),11.0*96.0/72.0)*72.0/96.0).clamp(6.0,48.0),"Bold":get("font-weight")=="bold","Italic":get("font-style")=="italic",
        "Underline":!get("text-underline-style").is_empty()&&get("text-underline-style")!="none","Foreground":hex(get("color")),"Background":hex(get("background-color")),
        "HorizontalAlignment":if horizontal=="center"{"center"}else if matches!(horizontal,"end"|"right")||horizontal.is_empty()&&numeric{"right"}else{"left"},
        "VerticalAlignment":match vertical{"top"=>"top","middle"=>"center",_=>"bottom"},"WrapText":get("wrap-option")=="wrap",
        "BorderLeft":border("left"),"BorderTop":border("top"),"BorderRight":border("right"),"BorderBottom":border("bottom")})
}
