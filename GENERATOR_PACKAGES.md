# Generator Packages (`.zip`)

AutoChisel can load a generator from a `.zip` package placed in `autochisel/scripts/`.
Packages are read in memory; nothing is extracted to disk. The legacy loose `.cs`
scripts in `autochisel/scripts/` keep working unchanged and can be mixed with packages.

## Archive layout

All files must be at the archive root (no wrapping folder):

```
MyGenerator.zip
  generator.cs     required — the generator source
  logo.png         optional — shown instead of the default card icon
  guide.ru.md      optional — Russian guide, shown in the in-app Guide panel
  guide.en.md      optional — English guide, shown in the in-app Guide panel
  guide.gif        optional — animated demo shown in the guide media slot
```

- `generator.cs` is the canonical code file name. A package with exactly one root
  `.cs` file under any other name is also accepted, so an existing loose script can
  simply be zipped as-is.
- Exactly one root `.cs` file is required. Packages with zero or more than one root
  `.cs` file, or duplicate known entries, are rejected. Nested files/folders are
  ignored.
- The code must define the generator class (implementing `IShapeGenerator`) as a
  normal single-file script. A package that defines multiple generator classes still
  loads them, but is treated as ambiguous and cannot be deleted from the catalog.
- There is no manifest file. Optional author credit or contact text belongs at the
  top or bottom of `guide.ru.md` / `guide.en.md`; it is displayed as Markdown.
- `logo.png` is passed to the UI as raw bytes and drawn instead of the default
  card and rail icon. It must be a valid PNG no larger than 1024x1024; an
  oversized or invalid image falls back to the default icon.
- Guides are Markdown. If the requested language file is missing, the other language
  is shown instead. If neither exists, the standard built-in guide is used.
- `guide.gif` is an optional opaque looping animation, at most 320x180, 2 to 32
  frames and 1 MB. To show it, put a standalone image line in `guide.ru.md` and/or
  `guide.en.md` with the localized caption as its alt text:

  ```markdown
  ![Анимированная демонстрация](guide.gif)
  ```

  The shipped `guide.gif` plays in the guide's 16:9 media slot, with the caption
  from that language's guide under it; the Markdown line itself is hidden from the
  text column. Only the exact local target `guide.gif` is recognized. Other image
  paths and external URLs stay visible as literal text and are never loaded or
  fetched. A `guide.gif` entry larger than 1 MB is rejected with the whole package
  by the package size limits, like any other oversized entry. If `guide.gif` is
  absent, or is within the size limit but malformed, has an invalid size/frame
  count, or fails while decoding a frame, the built-in guide animation is used
  instead (a package GIF that fails mid-playback is released and the guide
  switches once to the built-in animation); when the image line is missing, the
  built-in animation is used without showing a package caption. A package without
  Markdown guides or with text-only guides is unchanged.
- Every package file is read from memory; nothing is extracted to disk and no
  network requests are made.

## Limits

| Item | Limit |
| --- | --- |
| Archive file size | 8 MB |
| Archive entries | 64 |
| Code entry (`generator.cs`) | 1 MB |
| `logo.png` | 2 MB, PNG only, max 1024x1024 |
| Each guide file | 256 KB |
| `guide.gif` | 1 MB, GIF only, max 320x180, 2–32 frames |
| Total decompressed package data | 4 MB |

A package that exceeds a limit (including `guide.gif` over 1 MB), is not a valid
zip, or fails to compile is skipped with a warning in the client log. A
`guide.gif` within 1 MB whose contents are not a valid GIF within the dimension
and frame limits is not a package-load error: the package loads and its guide
falls back to the built-in animation. Other packages and loose scripts continue
to load.

## Trusted code warning

Generator packages contain C# source that is compiled and executed inside the game
client process with the same permissions as the game itself. Only install packages
and loose scripts from authors you trust. The package reader limits size and
compression cost, but it is not a sandbox.

## Migrating old `.cs` scripts

1. Put the existing `.cs` file at the root of a `.zip` archive (keep its name or
   rename it to `generator.cs`).
2. Optionally add `logo.png`, `guide.ru.md`, `guide.en.md` and/or `guide.gif`.
3. Drop the archive into `autochisel/scripts/` and reopen the Model Browser.
4. Remove the old loose `.cs` file when convenient. If both exist and declare the
   same generator class, the package is loaded once and the loose duplicate is
   skipped with a warning.

## Deleting a generator

A package with one generator can be deleted from the catalog. After confirmation,
the exact unchanged `.zip` archive is moved to `autochisel/trash/generators/…` and
can be restored by moving it back. If the archive was modified after loading, is
missing, is outside the scripts folder, or shares its source with another loaded
generator, deletion is blocked with an explanation; reopen the browser after
editing a package to reload it.
