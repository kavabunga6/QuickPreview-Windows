# QuickPreview gallery

The [capture tool](../../tests/GithubScreenshots/README.md) renders the actual QuickPreview controls offscreen using generated demo files. Browser content comes from each embedded viewer at its measured position. The tool does not read desktop pixels.

The 13 examples cover an STL rotor, a STEP bracket and its source, an Excel workbook, a two-page PDF, a Word brief, a ZIP archive and its filtered listing, formatted JSON, a PNG landscape, two images side by side, a sample folder and Settings. The images use both Windows themes.

The [manifest](manifest.json) lists the dimensions, theme and SHA-256 hashes for each capture and its demo inputs. Settings has no document input. It displays the app's built-in developer links and the startup toggle.
