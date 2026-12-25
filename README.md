# Images to PDF

This small Windows app turns photos and screenshots into PDFs. You can also use it to add photos to a PDF you already have. It's one file, you don't have to install it, and it works completely offline.

![A PDF's pages shown as cards, with two photos placed after the first page](docs/add-to-pdf.png)

## Install

You need Windows 10 or 11.

1. Download **ImagesToPdf.exe** from the [latest release](https://github.com/ladishash/images-to-pdf/releases/latest) and put it in a folder you'll keep.
2. Open it. If you want it in the right-click menu too, click **Add to right-click menu**.

The app isn't code-signed, so Windows may warn you about an unknown publisher.

When there's a new version, close the app and replace the file. To get rid of it, click **Remove from right-click menu**, then delete the file and the folder `%APPDATA%\ImagesToPdf`.

## Use

### Turn images into a PDF

Drop your images into the window, paste them with Ctrl+V, or add them with the **+** button. Drag the cards into the order you want and click **Convert to PDF**. You get one PDF per image. If you'd rather have them all in one file, tick **Merge all images in one PDF file**.

![Five photos in the window, ready to become one PDF](docs/images.png)

### Add photos to a PDF

1. Drop the PDF into the window. Every page shows up as a card.
2. Drop your photos between the pages. A red line shows where they'll land. You can move, rotate or remove pages here too.
3. Click **Convert to PDF** and choose a name. If you pick the original's name, the app asks first and then replaces it. If it can't copy some of the pages, or another app changed the PDF in the meantime, it keeps the original and saves the new PDF next to it.

Your existing pages are copied as they are and not turned into pictures, so you can still select the text.

### From the right-click menu

| Right-click | What you get |
|---|---|
| Images > Convert to PDF | One PDF per image |
| Images > Merge into one PDF | One PDF with all of them |
| A PDF > Add photos to this PDF | The app opens with its pages loaded |

On Windows 11 you'll find these under **Show more options** (or Shift + right-click).

### More

There's a mini drop box, a small square that stays on top of your other windows. Drop images on it and they're converted right away. Right-click it for the options.

If your phone scans end up in a folder, like one in Google Drive, set that as the scan folder. The app then offers to add the new ones.

You can also change the page size, orientation and margins.

| Key | What it does |
|---|---|
| Ctrl+O | Add files |
| Ctrl+V | Paste images |
| Ctrl+A, Delete | Select all, remove the selected cards |
| Ctrl+Z | Undo the last change to the list |

## Quality and privacy

JPEG photos go into the PDF as they are, so they don't lose quality from being compressed again. Extra information like the GPS location is left out.

PNG screenshots are kept exactly, pixel for pixel. If a photo is saved as PNG, the app stores it as a high-quality JPEG, because the PDF would be several times bigger otherwise.

The app never goes online. It keeps its settings in `%APPDATA%\ImagesToPdf`, together with a list of the files it has converted. That's how it knows which scans are new.

## Known limits

- You can't add protected (encrypted) PDFs, and that includes some that open without a password.
- If you add photos to a signed PDF, the copy no longer counts as signed. The app warns you first.
- If you have several PDFs in the list, only the first one keeps its bookmarks and form fields.
- HEIC, WebP and AVIF images only work if Windows has the codec for them. They haven't been tested.

## Build it yourself

You don't need Visual Studio, because it uses the C# compiler that comes with Windows. Run this in PowerShell:

```
powershell -ExecutionPolicy Bypass -File src\build.ps1
```

You'll find `ImagesToPdf.exe` in the main folder.

## License

[MIT](LICENSE)
