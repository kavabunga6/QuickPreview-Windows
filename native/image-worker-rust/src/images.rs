use std::fs::{File, OpenOptions};
use std::io::{self, BufRead, BufReader, Cursor, Read, Seek, SeekFrom, Write};
use std::os::windows::io::AsRawHandle;
use std::path::Path;
use std::ptr;

use crate::{Result, WorkerError};
use windows::core::{w, Interface, Owned, PROPVARIANT};
use windows::Win32::Foundation::HANDLE;
use windows::Win32::Graphics::Imaging::{
    CLSID_WICImagingFactory, GUID_WICPixelFormat32bppPBGRA, IWICBitmapFrameDecode,
    IWICBitmapSource, IWICImagingFactory, WICBitmapCacheOnLoad, WICBitmapDitherTypeErrorDiffusion,
    WICBitmapInterpolationModeFant, WICBitmapPaletteTypeMedianCut,
    WICBitmapTransformFlipHorizontal, WICBitmapTransformFlipVertical, WICBitmapTransformOptions,
    WICBitmapTransformRotate0, WICBitmapTransformRotate90, WICDecodeMetadataCacheOnDemand,
};
use windows::Win32::System::Com::StructuredStorage::PropVariantToUInt16;
use windows::Win32::System::Com::{
    CoCreateInstance, CoInitializeEx, CoUninitialize, CLSCTX_INPROC_SERVER,
    COINIT_APARTMENTTHREADED,
};
use windows::Win32::System::Memory::{
    MapViewOfFile, UnmapViewOfFile, FILE_MAP_WRITE, MEMORY_MAPPED_VIEW_ADDRESS,
};

const MAX_SOURCE_BYTES: u64 = 256 * 1024 * 1024;
const MAX_SOURCE_PIXELS: u64 = 64_000_000;
const MAX_OUTPUT_PIXELS: u64 = 16_000_000;
const MAX_SOURCE_EDGE: u32 = 32768;
const MAX_OUTPUT_EDGE: u32 = 16384;
const GENERIC_ERROR: &str = "Не удалось прочитать изображение. Файл может быть повреждён или использовать неподдерживаемую версию формата.";

/// A missing directory selects the pipe protocol. The existing file protocol
/// only negotiates a section for its original, explicitly opted-in WIC path.
pub(crate) struct ImageOutput<'a> {
    pub(crate) directory: Option<&'a Path>,
    pub(crate) shared_pixels: bool,
}

impl<'a> ImageOutput<'a> {
    pub(crate) fn new(directory: Option<&'a Path>) -> Self {
        Self {
            directory,
            shared_pixels: false,
        }
    }

    fn copy_wic(
        &mut self,
        source: &IWICBitmapSource,
        width: u32,
        height: u32,
        legacy_wic: bool,
    ) -> Result<()> {
        let (stride, bytes) = output_buffer_size(width, height)?;
        let negotiate = self.directory.is_none()
            || (legacy_wic && std::env::var("QUICKPREVIEW_WIC_SECTION").as_deref() == Ok("1"));
        if negotiate {
            if let Some(mut section) = PixelSection::request(width, height, bytes) {
                // SAFETY: the tightly packed PBGRA view has exactly stride * height bytes.
                unsafe {
                    source.CopyPixels(ptr::null(), stride, section.pixels())?;
                }
                // Failed WIC copies must not publish incomplete pixels. A fallback
                // decoder may negotiate a new section with different dimensions.
                self.shared_pixels = true;
                return Ok(());
            }
        }
        let mut pixels = vec![0_u8; bytes];
        // SAFETY: same checked stride and length as the shared section above.
        unsafe {
            source.CopyPixels(ptr::null(), stride, &mut pixels)?;
        }
        self.send_unmapped(width, height, &pixels)
    }

    pub(crate) fn send_pixels(&mut self, width: u32, height: u32, pixels: &[u8]) -> Result<()> {
        let (_, bytes) = output_buffer_size(width, height)?;
        if pixels.len() != bytes {
            return Err(WorkerError::Invalid(
                "Некорректные данные изображения предпросмотра.",
            ));
        }
        if self.directory.is_none() {
            if let Some(mut section) = PixelSection::request(width, height, bytes) {
                section.pixels().copy_from_slice(pixels);
                self.shared_pixels = true;
                return Ok(());
            }
        }
        self.send_unmapped(width, height, pixels)
    }

    fn send_unmapped(&self, width: u32, height: u32, pixels: &[u8]) -> Result<()> {
        if let Some(directory) = self.directory {
            return write_transport(directory, width, height, pixels);
        }
        // Exactly stride * height bytes, no delimiter before the final status.
        let mut output = io::stdout().lock();
        writeln!(output, "QPRAW01 {width} {height}")?;
        output.write_all(pixels)?;
        output.flush()?;
        Ok(())
    }
}

pub(crate) fn render(kind: &str, path: &Path, output: &mut ImageOutput<'_>) -> Result<String> {
    let extension = path
        .extension()
        .and_then(|value| value.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    if std::fs::metadata(path)?.len() > MAX_SOURCE_BYTES {
        return Err(WorkerError::Invalid(
            "Файл больше 256 МБ. Откройте его в профильном приложении.",
        ));
    }
    let preserve_resolution = kind == "native-image";
    if extension == "png" && preserve_resolution {
        return render_png(path, output);
    }
    if extension == "svg" || extension == "svgz" {
        return render_svg(path, output);
    }
    if extension == "kra" || extension == "ora" {
        let input = File::open(path)?;
        let mut archive =
            zip::ZipArchive::new(input).map_err(|_| WorkerError::Invalid(GENERIC_ERROR))?;
        if archive.len() > 4096 {
            return Err(WorkerError::Invalid(
                "Документ содержит слишком много элементов.",
            ));
        }
        let entry_name = if archive.file_names().any(|name| name == "mergedimage.png") {
            "mergedimage.png"
        } else {
            "Thumbnails/thumbnail.png"
        };
        let mut entry = archive
            .by_name(entry_name)
            .map_err(|_| WorkerError::Unsupported("В документе нет объединённого изображения."))?;
        const MAX_MERGED_BYTES: u64 = 32 * 1024 * 1024;
        if entry.size() > MAX_MERGED_BYTES {
            return Err(WorkerError::Invalid(
                "Объединённое изображение слишком большое.",
            ));
        }
        let mut bytes = Vec::new();
        entry
            .by_ref()
            .take(MAX_MERGED_BYTES + 1)
            .read_to_end(&mut bytes)?;
        if bytes.len() as u64 > MAX_MERGED_BYTES {
            return Err(WorkerError::Invalid(
                "Объединённое изображение слишком большое.",
            ));
        }
        return render_pure(Cursor::new(bytes), output, false);
    }
    // WIC provides installed Windows codecs, including HEIF/AVIF when present.
    // The Rust fallback covers interchange formats without native C delegates.
    match render_wic(path, output, preserve_resolution, &extension) {
        Ok(summary) => Ok(summary),
        Err(WorkerError::Invalid(message)) => Err(WorkerError::Invalid(message)),
        Err(_) => render_pure(
            BufReader::new(File::open(path)?),
            output,
            preserve_resolution,
        ),
    }
}

fn render_wic(
    path: &Path,
    output: &mut ImageOutput<'_>,
    preserve_resolution: bool,
    extension: &str,
) -> Result<String> {
    let mut input = File::open(path)?;
    let mut signature = [0_u8; 8];
    let is_png = input.read_exact(&mut signature).is_ok() && signature == *b"\x89PNG\r\n\x1a\n";
    let png = if is_png {
        Some(read_png_information(&mut input)?)
    } else {
        None
    };
    input.rewind()?;
    let _apartment = Apartment::initialize()?;
    // SAFETY: the File and apartment outlive the generated COM interfaces;
    // source/output sizes are validated before any CopyPixels allocation.
    unsafe {
        let factory: IWICImagingFactory =
            CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER)?;
        let decoder = factory.CreateDecoderFromFileHandle(
            input.as_raw_handle() as usize,
            ptr::null(),
            WICDecodeMetadataCacheOnDemand,
        )?;
        let count = decoder.GetFrameCount()?;
        if !(1..=256).contains(&count) {
            return Err(WorkerError::Invalid(
                "В изображении слишком много кадров для быстрого предпросмотра.",
            ));
        }
        let mut selected = decoder.GetFrame(0)?;
        if extension == "ico" || extension == "cur" {
            let (width, height) = source_size(&selected.cast()?)?;
            let mut largest = u64::from(width) * u64::from(height);
            for index in 1..count {
                let candidate = decoder.GetFrame(index)?;
                let (width, height) = source_size(&candidate.cast()?)?;
                let area = u64::from(width) * u64::from(height);
                if area > largest {
                    selected = candidate;
                    largest = area;
                }
            }
        }
        let mut source: IWICBitmapSource = selected.cast()?;
        let (width, height) = source_size(&source)?;
        validate_source_dimensions(width, height)?;
        let orientation = if let Some(information) = png {
            if (width, height) != (information.width, information.height) {
                return Err(WorkerError::Invalid(
                    "Размеры изображения изменились во время чтения.",
                ));
            }
            information.orientation
        } else {
            frame_orientation(&selected)
        };
        let options = orientation_options(orientation);
        if options != WICBitmapTransformRotate0 {
            source = factory
                .CreateBitmapFromSource(&source, WICBitmapCacheOnLoad)?
                .cast()?;
            let rotator = factory.CreateBitmapFlipRotator()?;
            rotator.Initialize(&source, options)?;
            source = rotator.cast()?;
        }
        let (original_width, original_height) = source_size(&source)?;
        let longest_edge = if preserve_resolution {
            MAX_OUTPUT_EDGE
        } else {
            2400
        };
        let mut ratio = 1_f64
            .min(
                (MAX_OUTPUT_PIXELS as f64
                    / (f64::from(original_width) * f64::from(original_height)))
                .sqrt(),
            )
            .min(f64::from(longest_edge) / f64::from(original_width.max(original_height)));
        if ratio < 1.0 {
            ratio *= 0.9999;
            let scaler = factory.CreateBitmapScaler()?;
            scaler.Initialize(
                &source,
                ((f64::from(original_width) * ratio + 0.5) as u32).max(1),
                ((f64::from(original_height) * ratio + 0.5) as u32).max(1),
                WICBitmapInterpolationModeFant,
            )?;
            source = scaler.cast()?;
        }
        if source.GetPixelFormat()? != GUID_WICPixelFormat32bppPBGRA {
            let converter = factory.CreateFormatConverter()?;
            converter.Initialize(
                &source,
                &GUID_WICPixelFormat32bppPBGRA,
                WICBitmapDitherTypeErrorDiffusion,
                None,
                0.0,
                WICBitmapPaletteTypeMedianCut,
            )?;
            source = converter.cast()?;
        }
        let (width, height) = source_size(&source)?;
        output.copy_wic(&source, width, height, true)?;
        Ok(summary(original_width, original_height, width, height))
    }
}

// The parent owns the section and reads it only after successful child exit.
// The memory protocol falls back to raw bytes in the pipe if mapping fails.
struct PixelSection {
    view: MEMORY_MAPPED_VIEW_ADDRESS,
    bytes: usize,
}

impl PixelSection {
    fn request(width: u32, height: u32, bytes: usize) -> Option<Self> {
        {
            let mut output = io::stdout().lock();
            writeln!(output, "QPBGR01 {width} {height}").ok()?;
            output.flush().ok()?;
        }
        let mut reply = String::new();
        io::stdin().lock().take(24).read_line(&mut reply).ok()?;
        let digits = reply.strip_suffix('\n')?.trim_end_matches('\r');
        if !digits.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        let handle = HANDLE(digits.parse::<usize>().ok()? as *mut _);
        if handle.is_invalid() {
            return None;
        }
        // SAFETY: the parent duplicates a mapping handle into this child before
        // replying. A successful view retains the section after this handle closes.
        let view = unsafe {
            let owned = Owned::new(handle);
            MapViewOfFile(*owned, FILE_MAP_WRITE, 0, 0, bytes)
        };
        if view.Value.is_null() {
            return None;
        }
        Some(Self { view, bytes })
    }

    fn pixels(&mut self) -> &mut [u8] {
        // SAFETY: the private mapping covers exactly the validated output size.
        // This worker is its only writer, and the slice cannot outlive this view.
        unsafe { std::slice::from_raw_parts_mut(self.view.Value.cast(), self.bytes) }
    }
}

impl Drop for PixelSection {
    fn drop(&mut self) {
        // SAFETY: this is the unique owner of the view returned by MapViewOfFile.
        unsafe {
            let _ = UnmapViewOfFile(self.view);
        }
    }
}

unsafe fn frame_orientation(frame: &IWICBitmapFrameDecode) -> u16 {
    let Ok(reader) = frame.GetMetadataQueryReader() else {
        return 1;
    };
    for query in [w!("/app1/ifd/{ushort=274}"), w!("/ifd/{ushort=274}")] {
        let mut value = PROPVARIANT::new();
        if reader.GetMetadataByName(query, &mut value).is_ok() {
            if let Ok(orientation) = PropVariantToUInt16(&value) {
                if (1..=8).contains(&orientation) {
                    return orientation;
                }
            }
        }
    }
    1
}

fn render_pure<R: std::io::BufRead + Seek>(
    mut input: R,
    output: &mut ImageOutput<'_>,
    preserve_resolution: bool,
) -> Result<String> {
    use image::ImageDecoder;
    let mut signature = [0_u8; 8];
    let is_png = input.read_exact(&mut signature).is_ok() && signature == *b"\x89PNG\r\n\x1a\n";
    let png = if is_png {
        Some(read_png_information(&mut input)?)
    } else {
        None
    };
    input.rewind()?;
    let mut reader = image::ImageReader::new(input)
        .with_guessed_format()
        .map_err(|_| WorkerError::Invalid(GENERIC_ERROR))?;
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(MAX_SOURCE_EDGE);
    limits.max_image_height = Some(MAX_SOURCE_EDGE);
    limits.max_alloc = Some(512 * 1024 * 1024);
    reader.limits(limits);
    let mut decoder = reader.into_decoder().map_err(image_error)?;
    let (width, height) = decoder.dimensions();
    validate_source_dimensions(width, height)?;
    let orientation = png
        .and_then(|information| {
            image::metadata::Orientation::from_exif(information.orientation as u8)
        })
        .unwrap_or_else(|| {
            decoder
                .orientation()
                .unwrap_or(image::metadata::Orientation::NoTransforms)
        });
    let mut image = image::DynamicImage::from_decoder(decoder).map_err(image_error)?;
    image.apply_orientation(orientation);
    let (original_width, original_height) = (image.width(), image.height());
    let longest_edge = if preserve_resolution {
        MAX_OUTPUT_EDGE
    } else {
        2400
    };
    let ratio = 1_f64
        .min(
            (MAX_OUTPUT_PIXELS as f64 / (f64::from(original_width) * f64::from(original_height)))
                .sqrt(),
        )
        .min(f64::from(longest_edge) / f64::from(original_width.max(original_height)));
    if ratio < 1.0 {
        let width = ((f64::from(original_width) * ratio).floor() as u32).max(1);
        let height = ((f64::from(original_height) * ratio).floor() as u32).max(1);
        image = image.resize_exact(width, height, image::imageops::FilterType::Triangle);
    }
    let (width, height) = (image.width(), image.height());
    output_buffer_size(width, height)?;
    let mut pixels = image.into_rgba8().into_raw();
    for pixel in pixels.as_chunks_mut::<4>().0 {
        let alpha = u16::from(pixel[3]);
        let red = (u16::from(pixel[0]) * alpha + 127) / 255;
        let green = (u16::from(pixel[1]) * alpha + 127) / 255;
        let blue = (u16::from(pixel[2]) * alpha + 127) / 255;
        pixel[0] = blue as u8;
        pixel[1] = green as u8;
        pixel[2] = red as u8;
    }
    output.send_pixels(width, height, &pixels)?;
    Ok(summary(original_width, original_height, width, height))
}

fn image_error(error: image::ImageError) -> WorkerError {
    match error {
        image::ImageError::Unsupported(_) => {
            WorkerError::Unsupported("Для этого изображения нет доступного декодера Rust/WIC.")
        }
        _ => WorkerError::Invalid(GENERIC_ERROR),
    }
}

fn summary(original_width: u32, original_height: u32, width: u32, height: u32) -> String {
    if (original_width, original_height) == (width, height) {
        format!("{width} × {height}")
    } else {
        format!("{original_width} × {original_height} · уменьшено для предпросмотра до {width} × {height}")
    }
}

fn render_svg(path: &Path, output: &mut ImageOutput<'_>) -> Result<String> {
    if std::fs::metadata(path)?.len() > 2 * 1024 * 1024 {
        return Err(WorkerError::Invalid(
            "SVG слишком большой для быстрого предпросмотра.",
        ));
    }
    let mut data = std::fs::read(path)?;
    if data.starts_with(&[0x1f, 0x8b]) {
        let mut expanded = Vec::new();
        flate2::read::GzDecoder::new(Cursor::new(data))
            .take(2 * 1024 * 1024 + 1)
            .read_to_end(&mut expanded)?;
        if expanded.len() > 2 * 1024 * 1024 {
            return Err(WorkerError::Invalid(
                "SVG слишком большой для быстрого предпросмотра.",
            ));
        }
        data = expanded;
    }
    validate_svg_xml(&data)?;
    let mut options = resvg::usvg::Options::default();
    options.fontdb_mut().load_system_fonts();
    // External image URLs/paths must not be fetched or opened while previewing.
    options.image_href_resolver.resolve_string = Box::new(|_, _| None);
    let tree = resvg::usvg::Tree::from_data(&data, &options)
        .map_err(|_| WorkerError::Invalid("Не удалось прочитать SVG."))?;
    let size = tree.size();
    let original_width = size.width().ceil() as u32;
    let original_height = size.height().ceil() as u32;
    validate_source_dimensions(original_width, original_height)?;
    let scale = 1_f32.min(2400_f32 / size.width().max(size.height()));
    let width = (size.width() * scale).ceil().max(1.0) as u32;
    let height = (size.height() * scale).ceil().max(1.0) as u32;
    output_buffer_size(width, height)?;
    let mut pixmap = resvg::tiny_skia::Pixmap::new(width, height)
        .ok_or(WorkerError::Invalid("Не хватает памяти для SVG."))?;
    resvg::render(
        &tree,
        resvg::tiny_skia::Transform::from_scale(scale, scale),
        &mut pixmap.as_mut(),
    );
    let mut pixels = pixmap.take();
    for pixel in pixels.as_chunks_mut::<4>().0 {
        pixel.swap(0, 2);
    }
    output.send_pixels(width, height, &pixels)?;
    Ok(summary(original_width, original_height, width, height))
}

fn validate_svg_xml(data: &[u8]) -> Result<()> {
    let text = std::str::from_utf8(data).map_err(|_| {
        WorkerError::Unsupported("Для этой кодировки SVG требуется исходный обработчик.")
    })?;
    let mut reader = quick_xml::Reader::from_str(text);
    let mut depth = 0_u32;
    loop {
        match reader.read_event() {
            Ok(quick_xml::events::Event::Start(_)) => {
                depth += 1;
                if depth > 128 {
                    return Err(WorkerError::Invalid(
                        "SVG содержит слишком много вложенных элементов.",
                    ));
                }
            }
            Ok(quick_xml::events::Event::End(_)) => depth = depth.saturating_sub(1),
            Ok(quick_xml::events::Event::DocType(_)) => {
                return Err(WorkerError::Invalid("DTD в SVG не разрешён."))
            }
            Ok(quick_xml::events::Event::Eof) => return Ok(()),
            Ok(_) => {}
            Err(_) => return Err(WorkerError::Invalid("Некорректный XML SVG.")),
        }
    }
}

struct Apartment;

impl Apartment {
    fn initialize() -> Result<Self> {
        // SAFETY: this worker owns its main thread and initializes it once as
        // an STA. Apartment is declared before COM interfaces, so it drops last.
        unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()? };
        Ok(Self)
    }
}

impl Drop for Apartment {
    fn drop(&mut self) {
        // SAFETY: the successful CoInitializeEx on this same thread is paired.
        unsafe { CoUninitialize() };
    }
}

fn render_png(path: &Path, output: &mut ImageOutput<'_>) -> Result<String> {
    let mut input = File::open(path)?;
    if input.metadata()?.len() > MAX_SOURCE_BYTES {
        return Err(WorkerError::Invalid(
            "Файл больше 256 МБ. Откройте его в профильном приложении.",
        ));
    }
    let information = read_png_information(&mut input)?;
    input.rewind()?;
    let _apartment = Apartment::initialize()?;

    // SAFETY: generated windows-rs interfaces supply the WIC ABI. The input
    // File remains alive until every decoder/source interface below is dropped;
    // every output buffer is dimension-checked before passing it to CopyPixels.
    unsafe {
        let factory: IWICImagingFactory =
            CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER)?;
        let decoder = factory.CreateDecoderFromFileHandle(
            input.as_raw_handle() as usize,
            ptr::null(),
            WICDecodeMetadataCacheOnDemand,
        )?;
        if !(1..=256).contains(&decoder.GetFrameCount()?) {
            return Err(WorkerError::Invalid(
                "В изображении слишком много кадров для быстрого предпросмотра.",
            ));
        }
        let mut source: IWICBitmapSource = decoder.GetFrame(0)?.cast()?;
        let (width, height) = source_size(&source)?;
        validate_source_dimensions(width, height)?;
        if (width, height) != (information.width, information.height) {
            return Err(WorkerError::Invalid(
                "Размеры изображения изменились во время чтения.",
            ));
        }

        let options = orientation_options(information.orientation);
        if options != WICBitmapTransformRotate0 {
            // WPF's TransformedBitmap caches decoder pixels before rotation,
            // avoiding repeated PNG row decompression in the rotator.
            source = factory
                .CreateBitmapFromSource(&source, WICBitmapCacheOnLoad)?
                .cast()?;
            let rotator = factory.CreateBitmapFlipRotator()?;
            rotator.Initialize(&source, options)?;
            source = rotator.cast()?;
        }
        let (oriented_width, oriented_height) = source_size(&source)?;
        let mut ratio = 1.0_f64
            .min(
                (MAX_OUTPUT_PIXELS as f64 / (oriented_width as f64 * oriented_height as f64))
                    .sqrt(),
            )
            .min(MAX_OUTPUT_EDGE as f64 / oriented_width.max(oriented_height) as f64);
        if ratio < 1.0 {
            ratio *= 0.9999;
            let width = ((oriented_width as f64 * ratio + 0.5) as u32).max(1);
            let height = ((oriented_height as f64 * ratio + 0.5) as u32).max(1);
            let scaler = factory.CreateBitmapScaler()?;
            scaler.Initialize(&source, width, height, WICBitmapInterpolationModeFant)?;
            source = scaler.cast()?;
        }

        if source.GetPixelFormat()? != GUID_WICPixelFormat32bppPBGRA {
            let converter = factory.CreateFormatConverter()?;
            converter.Initialize(
                &source,
                &GUID_WICPixelFormat32bppPBGRA,
                WICBitmapDitherTypeErrorDiffusion,
                None,
                0.0,
                WICBitmapPaletteTypeMedianCut,
            )?;
            source = converter.cast()?;
        }
        let (width, height) = source_size(&source)?;
        output.copy_wic(&source, width, height, false)?;
        let mut summary = format!("{oriented_width} × {oriented_height}");
        if ratio < 1.0 {
            summary.push_str(&format!(
                " · уменьшено для предпросмотра до {width} × {height}"
            ));
        }
        Ok(summary)
    }
}

unsafe fn source_size(source: &IWICBitmapSource) -> Result<(u32, u32)> {
    let (mut width, mut height) = (0, 0);
    source.GetSize(&mut width, &mut height)?;
    Ok((width, height))
}

fn orientation_options(orientation: u16) -> WICBitmapTransformOptions {
    // These are the exact transform flags produced by WPF TransformedBitmap's
    // GetParamsFromTransform for the existing C# EXIF transform groups.
    match orientation {
        2 => WICBitmapTransformFlipHorizontal,
        3 => WICBitmapTransformOptions(
            WICBitmapTransformFlipHorizontal.0 | WICBitmapTransformFlipVertical.0,
        ),
        4 => WICBitmapTransformFlipVertical,
        5 => WICBitmapTransformOptions(
            WICBitmapTransformRotate90.0 | WICBitmapTransformFlipVertical.0,
        ),
        6 => WICBitmapTransformRotate90,
        7 => WICBitmapTransformOptions(
            WICBitmapTransformRotate90.0 | WICBitmapTransformFlipHorizontal.0,
        ),
        8 => WICBitmapTransformOptions(
            WICBitmapTransformRotate90.0
                | WICBitmapTransformFlipHorizontal.0
                | WICBitmapTransformFlipVertical.0,
        ),
        _ => WICBitmapTransformRotate0,
    }
}

pub(crate) fn write_transport(
    directory: &Path,
    width: u32,
    height: u32,
    pixels: &[u8],
) -> Result<()> {
    let (_, expected) = output_buffer_size(width, height)?;
    if pixels.len() != expected {
        return Err(WorkerError::Invalid(
            "Некорректные данные изображения предпросмотра.",
        ));
    }
    let mut output = OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(directory.join("preview.bgra"))?;
    let mut header = [0_u8; 32];
    header[..8].copy_from_slice(b"QPBGR01\0");
    header[8..12].copy_from_slice(&width.to_le_bytes());
    header[12..16].copy_from_slice(&height.to_le_bytes());
    header[16..24].copy_from_slice(&96_f64.to_le_bytes());
    header[24..32].copy_from_slice(&96_f64.to_le_bytes());
    output.write_all(&header)?;
    output.write_all(pixels)?;
    output.flush()?;
    Ok(())
}

fn output_buffer_size(width: u32, height: u32) -> Result<(u32, usize)> {
    if width == 0
        || height == 0
        || width > MAX_OUTPUT_EDGE
        || height > MAX_OUTPUT_EDGE
        || u64::from(width) * u64::from(height) > MAX_OUTPUT_PIXELS
    {
        return Err(WorkerError::Invalid(
            "Изображение превышает предел памяти предпросмотра.",
        ));
    }
    let stride = width
        .checked_mul(4)
        .ok_or(WorkerError::Invalid(GENERIC_ERROR))?;
    let bytes = u64::from(stride) * u64::from(height);
    Ok((stride, bytes as usize))
}

fn validate_source_dimensions(width: u32, height: u32) -> Result<()> {
    if width == 0
        || height == 0
        || width > MAX_SOURCE_EDGE
        || height > MAX_SOURCE_EDGE
        || u64::from(width) * u64::from(height) > MAX_SOURCE_PIXELS
    {
        return Err(WorkerError::Invalid(
            "Изображение слишком большое для быстрого предпросмотра (более 64 Мп или 32768 пикселей по стороне).",
        ));
    }
    Ok(())
}

struct PngInformation {
    width: u32,
    height: u32,
    orientation: u16,
}

fn read_png_information<R: Read + Seek>(input: &mut R) -> Result<PngInformation> {
    let total = input.seek(SeekFrom::End(0))?;
    input.rewind()?;
    let mut header = [0_u8; 33];
    input.read_exact(&mut header)?;
    if header[..8] != *b"\x89PNG\r\n\x1a\n"
        || be_u32(&header[8..12]) != 13
        || header[12..16] != *b"IHDR"
    {
        return Err(WorkerError::Invalid(
            "Файл не содержит корректного изображения PNG.",
        ));
    }
    let width = be_u32(&header[16..20]);
    let height = be_u32(&header[20..24]);
    validate_source_dimensions(width, height)?;
    let mut orientation = 1;
    while input.stream_position()? < total {
        let mut chunk = [0_u8; 8];
        input.read_exact(&mut chunk)?;
        let length = u64::from(be_u32(&chunk[..4]));
        let start = input.stream_position()?;
        let remaining = total.saturating_sub(start);
        if remaining < 4 || length > remaining - 4 {
            return Err(WorkerError::Invalid("Данные изображения PNG повреждены."));
        }
        let end = start + length + 4;
        match &chunk[4..8] {
            b"acTL" => {
                if length != 8 {
                    return Err(WorkerError::Invalid("Данные изображения PNG повреждены."));
                }
                let mut count = [0_u8; 4];
                input.read_exact(&mut count)?;
                if !(1..=256).contains(&be_u32(&count)) {
                    return Err(WorkerError::Invalid(
                        "В изображении слишком много кадров для быстрого предпросмотра.",
                    ));
                }
            }
            b"eXIf" => orientation = read_png_exif_orientation(input, length)?,
            _ => {}
        }
        input.seek(SeekFrom::Start(end))?;
        if &chunk[4..8] == b"IEND" {
            break;
        }
    }
    Ok(PngInformation {
        width,
        height,
        orientation,
    })
}

fn read_png_exif_orientation<R: Read + Seek>(input: &mut R, length: u64) -> Result<u16> {
    if length < 8 {
        return Ok(1);
    }
    let start = input.stream_position()?;
    let mut header = [0_u8; 8];
    input.read_exact(&mut header)?;
    let little = match &header[..2] {
        b"II" => true,
        b"MM" => false,
        _ => return Ok(1),
    };
    if exif_u16(&header[2..4], little) != 42 {
        return Ok(1);
    }
    let offset = u64::from(exif_u32(&header[4..8], little));
    if offset < 8 || offset > length - 2 {
        return Ok(1);
    }
    input.seek(SeekFrom::Start(start + offset))?;
    let mut count = [0_u8; 2];
    input.read_exact(&mut count)?;
    let count = u64::from(exif_u16(&count, little));
    if count * 12 > start + length - input.stream_position()? {
        return Ok(1);
    }
    for _ in 0..count {
        let mut entry = [0_u8; 12];
        input.read_exact(&mut entry)?;
        if exif_u16(&entry[..2], little) != 0x112 {
            continue;
        }
        if exif_u16(&entry[2..4], little) != 3 || exif_u32(&entry[4..8], little) != 1 {
            return Ok(1);
        }
        let value = exif_u16(&entry[8..10], little);
        return Ok(if (1..=8).contains(&value) { value } else { 1 });
    }
    Ok(1)
}

fn be_u32(bytes: &[u8]) -> u32 {
    u32::from_be_bytes([bytes[0], bytes[1], bytes[2], bytes[3]])
}

fn exif_u16(bytes: &[u8], little: bool) -> u16 {
    let bytes = [bytes[0], bytes[1]];
    if little {
        u16::from_le_bytes(bytes)
    } else {
        u16::from_be_bytes(bytes)
    }
}

fn exif_u32(bytes: &[u8], little: bool) -> u32 {
    let bytes = [bytes[0], bytes[1], bytes[2], bytes[3]];
    if little {
        u32::from_le_bytes(bytes)
    } else {
        u32::from_be_bytes(bytes)
    }
}
