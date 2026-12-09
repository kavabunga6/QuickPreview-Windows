# Image and PDF backends

Every backend runs after the parent's start barrier in the same disposable,
resource-limited worker. Successful visual output is actual decoded/rendered
PBGRA32 data in `preview.bgra`, not an icon or a metadata placeholder.

| Input | Rust worker backend |
|---|---|
| PNG | Windows WIC, same first-frame pixel transport and limits as the PNG comparison |
| JPEG/JFIF, BMP/DIB, GIF, TIFF, ICO/CUR, JPEG XR/WDP | Windows WIC; first frame, EXIF orientation, largest ICO/CUR frame |
| WebP, TGA, DDS, EXR, HDR, QOI, PNM family | Installed WIC codec when available; otherwise the pure Rust `image` decoders and supported variants |
| HEIF/HEIC, AVIF, camera RAW | Installed WIC codec when available; explicitly Unsupported when absent |
| KRA / ORA | Bounded ZIP read of mergedimage.png or thumbnail, decoded as a real image |
| SVG / SVGZ | resvg, 2 MiB expanded XML limit, depth 128, no DTD or external image reads |
| PDF | Windows.Data.Pdf page rendering and WinRT bitmap decoding into the same PBGRA32 transport |

Inputs retain the 256 MiB / 64 MP / 32768-side image budget; decoded output is
at most 16 MP / 16384 pixels per side. Advanced image previews fit a 2400-pixel
long edge. PNG/APNG metadata bounds are also checked in embedded KRA/ORA PNGs.
HDR sources are displayed through an 8-bit preview rather than an HDR surface.
PDF pages use the existing native PDF destination budget (up to 1800 pixels
on the long edge, at most 2× page size).

PDF writes `payload.json` with Kind="pdf", PageCount, PageIndex, Width and
Height alongside its pixel transport. Default page is zero; a trusted parent
can place `request.json` containing PageIndex in the output directory before
starting the worker. Requests are read only after the start marker.

Formats without a working WIC or Rust decoder report Unsupported so the
application may retain its established fallback. This includes proprietary
or optional formats such as PSD/PSB, JPEG2000/JXL, PCX and XCF when no installed
WIC codec handles them; a file icon is never reported as a successful render.
