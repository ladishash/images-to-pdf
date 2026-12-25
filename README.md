# Images to PDF

A small Windows app that turns photos and screenshots into PDFs, and adds photos to a PDF you already have. It's a single file, you don't have to install anything, and it works completely offline.

![A PDF's pages shown as cards, with two photos placed after the first page](docs/add-to-pdf.png)

## Install

You need Windows 10 or 11.

1. Download **ImagesToPdf.exe** from the [latest release](https://github.com/ladishash/images-to-pdf/releases/latest) and put it in a folder you'll keep.
2. Open it. To get it in the right-click menu too, click **Add to right-click menu**.

Windows may warn about an unknown publisher, because the app isn't code-signed.

To update, close the app and replace the file. To uninstall, click **Remove from right-click menu**, then delete the file and the folder `%APPDATA%\ImagesToPdf`.

## Use

### Turn images into a PDF

Drop images into the window, paste them with Ctrl+V, or use the **+** button. Drag the cards into order and click **Convert to PDF**. You get one PDF per image, or a single one with **Merge all images in one PDF file**.

![Five photos in the window, ready to become one PDF](docs/images.png)

### Add photos to a PDF

1. Drop the PDF into the window. Each page becomes a card.
2. Drop photos between the pages. A red line shows where they'll go. You can also move, rotate or remove pages.
3. Click **Convert to PDF** and choose a name. Picking the original's name replaces it, after asking. If some of its pages can't be copied, or another app changed it in the meantime, the original is kept and the new PDF is saved next to it.

The existing pages are copied, not turned into pictures, so their text stays selectable.

### From the right-click menu

| Right-click | What you get |
|---|---|
| Images > Convert to PDF | One PDF per image |
| Images > Merge into one PDF | One PDF with all of them |
| A PDF > Add photos to this PDF | The app opens with its pages loaded |

On Windows 11 these are under **Show more options** (or Shift + right-click).

### More

The mini drop box is a small square that stays on top of other windows. Drop images on it to convert them right away, or right-click it for its options.

If your phone scans arrive in a folder, for example in Google Drive, set it as the scan folder and the app offers to add the new ones.

You can also set the page size, orientation and margins.

| Key | What it does |
|---|---|
| Ctrl+O | Add files |
| Ctrl+V | Paste images |
| Ctrl+A, Delete | Select all, remove the selected cards |
| Ctrl+Z | Undo the last change to the list |

## Quality and privacy

- JPEG photos go into the PDF unchanged, without being compressed again. Extra information such as the GPS location is left out.
- PNG screenshots are stored exactly, pixel for pixel. Photos saved as PNG are stored as high-quality JPEG, because the PDF would be several times bigger otherwise.
- The app never goes online. Its settings are in `%APPDATA%\ImagesToPdf`, along with a list of the files it has converted, so it can tell which scans are new.

## Known limits

- Protected (encrypted) PDFs can't be added, even some that open without a password.
- Adding photos to a signed PDF makes a copy that no longer counts as signed. The app warns you first.
- With several PDFs in the list, only the first one's bookmarks and form fields are kept.
- HEIC, WebP and AVIF images only work if Windows has the codec for them, and haven't been tested.

## Build it yourself

No Visual Studio needed: it uses the C# compiler that comes with Windows. In PowerShell:

```
powershell -ExecutionPolicy Bypass -File src\build.ps1
```

This makes `ImagesToPdf.exe` in the main folder.

## License

[MIT](LICENSE)
