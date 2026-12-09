# Rust image, SVG and PDF bridge smoke

Build the Rust worker first, then run:

```powershell
dotnet run --project tests/RustMediaSmoke/RustMediaSmoke.csproj -c Release
```

An optional first argument selects a different Rust worker executable. The
harness enables that worker only in its own process and uses the actual C#
Rust bridge, production containment and image/PDF caches. It opens no windows
or hooks and does not change the installed application.

Generated fixtures cover PNG alpha/cache/changed source, BMP/GIF/TIFF/WebP,
JPEG EXIF, largest ICO, KRA/ORA merged images, SVG/SVGZ vector and embedded
raster output, blocked external SVG image, rejected DTD/depth, real PDF page
pixels and two-page navigation. Replacing a PDF with the same length and page
count must reject both cached and uncached pages in old sessions, then expose
the replacement's new pixels after reopening. Cached sources stay unlocked.
