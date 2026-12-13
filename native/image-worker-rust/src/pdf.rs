use std::os::windows::ffi::OsStrExt;
use std::path::Path;

use windows::core::HSTRING;
use windows::Data::Pdf::{PdfDocument, PdfPageRenderOptions};
use windows::Graphics::Imaging::{
    BitmapAlphaMode, BitmapDecoder, BitmapPixelFormat, BitmapTransform, ColorManagementMode,
    ExifOrientationMode,
};
use windows::Storage::StorageFile;
use windows::Storage::Streams::InMemoryRandomAccessStream;
use windows::Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED};

use crate::{images::ImageOutput, write_payload_bytes, Result, WorkerError};

struct Apartment;

impl Apartment {
    fn initialize() -> Result<Self> {
        // SAFETY: this disposable worker owns its main thread; a fresh MTA lets
        // WinRT asynchronous operations complete without a UI dispatcher.
        unsafe { RoInitialize(RO_INIT_MULTITHREADED)? };
        Ok(Self)
    }
}

impl Drop for Apartment {
    fn drop(&mut self) {
        // SAFETY: paired with this thread's successful RoInitialize.
        unsafe { RoUninitialize() };
    }
}

pub(crate) fn render(path: &Path, page_index: u32, output: &mut ImageOutput<'_>) -> Result<String> {
    if std::fs::metadata(path)?.len() > 256 * 1024 * 1024 {
        return Err(WorkerError::Invalid(
            "PDF больше 256 МБ для быстрого предпросмотра.",
        ));
    }
    let _apartment = Apartment::initialize()?;
    let wide: Vec<u16> = path.as_os_str().encode_wide().collect();
    let filename = HSTRING::from_wide(&wide)?;
    let file = StorageFile::GetFileFromPathAsync(&filename)?.get()?;
    let document = PdfDocument::LoadFromFileAsync(&file)?.get()?;
    let page_count = document.PageCount()?;
    if page_count == 0 {
        return Err(WorkerError::Invalid("В PDF нет страниц для предпросмотра."));
    }
    let page_index = match output.directory {
        Some(directory) => requested_page(directory)?,
        None => page_index,
    };
    if page_index >= page_count {
        return Err(WorkerError::Invalid(
            "Запрошенная страница PDF не существует.",
        ));
    }
    let page = document.GetPage(page_index)?;
    let stream = InMemoryRandomAccessStream::new()?;
    let result = (|| {
        let size = page.Size()?;
        if !size.Width.is_finite()
            || !size.Height.is_finite()
            || size.Width <= 0.0
            || size.Height <= 0.0
        {
            return Err(WorkerError::Invalid("Некорректный размер страницы PDF."));
        }
        // Match the native C# PDF fallback's destination budget.
        let scale = 2_f64.min(1800_f64 / f64::from(size.Width.max(size.Height)));
        let width = (f64::from(size.Width) * scale).round().max(1.0) as u32;
        let height = (f64::from(size.Height) * scale).round().max(1.0) as u32;
        let options = PdfPageRenderOptions::new()?;
        options.SetDestinationWidth(width)?;
        options.SetDestinationHeight(height)?;
        page.RenderWithOptionsToStreamAsync(&stream, &options)?
            .get()?;
        stream.Seek(0)?;
        let decoder = BitmapDecoder::CreateAsync(&stream)?.get()?;
        let width = decoder.PixelWidth()?;
        let height = decoder.PixelHeight()?;
        if width == 0
            || height == 0
            || width > 16384
            || height > 16384
            || u64::from(width) * u64::from(height) > 16_000_000
        {
            return Err(WorkerError::Invalid(
                "Изображение PDF превышает предел памяти предпросмотра.",
            ));
        }
        let transform = BitmapTransform::new()?;
        let pixels = decoder
            .GetPixelDataTransformedAsync(
                BitmapPixelFormat::Bgra8,
                BitmapAlphaMode::Premultiplied,
                &transform,
                ExifOrientationMode::IgnoreExifOrientation,
                ColorManagementMode::DoNotColorManage,
            )?
            .get()?
            .DetachPixelData()?;
        output.send_pixels(width, height, &pixels)?;
        let metadata = serde_json::json!({
            "Kind": "pdf", "PageCount": page_count, "PageIndex": page_index,
            "Width": width, "Height": height
        });
        write_payload_bytes(output.directory, &serde_json::to_vec(&metadata)?)?;
        Ok(format!("PDF · страница {} из {page_count}", page_index + 1))
    })();
    let _ = page.Close();
    let _ = stream.Close();
    result
}

fn requested_page(directory: &Path) -> Result<u32> {
    let path = directory.join("request.json");
    if !path.exists() {
        return Ok(0);
    }
    if std::fs::metadata(&path)?.len() > 4096 {
        return Err(WorkerError::Invalid("Запрос страницы PDF слишком большой."));
    }
    let bytes = std::fs::read(path)?;
    let request: serde_json::Value = serde_json::from_slice(&bytes)?;
    match request.get("PageIndex") {
        None => Ok(0),
        Some(value) => value
            .as_u64()
            .and_then(|value| u32::try_from(value).ok())
            .ok_or(WorkerError::Invalid("Некорректный номер страницы PDF.")),
    }
}
