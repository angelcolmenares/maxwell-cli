#!/usr/bin/env bash
# ---
# description: Resize images (files or whole folders) into another folder without opening them - you never see the pixels, only one line per image. Keeps proportions, never enlarges, never touches the originals. Use it to make smaller copies, thumbnails, web versions, or to convert to jpg/png/webp.
# timeout: 600
# ---
# Usage: resize-images.sh (--max-side N | --max-pixels N | --width N | --height N) [options] PATH...
#
#   PATH          Images (png, jpg, jpeg, gif, webp, bmp) and folders of them: a folder means the images
#                 directly in it; with -r, all below, keeping the subfolders in the output.
#   --max-side N  The longer side at most N pixels - the usual choice ("fit in 1600").
#   --max-pixels N  At most N pixels in all.  --width N / --height N  At most that wide / high.
#   -o, --out DIR The folder for the new images. Default, when PATH is a single folder: <folder>-resized
#                 next to it. It can't be a source folder.
#   --format jpg|png|webp  Convert every image (transparency over white for jpg). Default: keep the format.
#   -q, --quality N  JPEG/WebP quality 1-100 (default 90).
#   -r, --recursive  Subfolders too.
#   --overwrite   Replace files already in the output folder (otherwise they're skipped and reported).
#
# Images that already fit are copied as they are, so the output folder is complete. Photos are turned
# upright by their EXIF orientation, and resized images lose their metadata (GPS, camera) but keep their
# color profile. Output: one line per image ("a.jpg  4032x3024 → 1600x1200  (3.2 MB → 412 KB)"), then a
# summary. Exit code 0 when no image failed, 1 when some did (their lines say why), 2 for a usage error
# or when neither Python with Pillow nor ImageMagick is installed (the message says what to install).
#
# Example: resize-images.sh --max-side 1600 photos      → photos-resized/
#          resize-images.sh --width 800 --format webp -o web/ photos/a.png photos/b.jpg

set -u

# The Maxwell that started this library (MAXWELL_CLI), else maxwell-cli on the PATH.
cli="${MAXWELL_CLI:-maxwell-cli}"
case "${OSTYPE:-}" in
  msys* | cygwin*) cli="${cli//\\//}" ;;
esac

if [ -z "${MAXWELL_CLI:-}" ] && ! command -v maxwell-cli >/dev/null 2>&1; then
  echo "resize-images.sh: can't find Maxwell: run this from a Maxwell agent (which sets MAXWELL_CLI) or put maxwell-cli on the PATH" >&2
  exit 2
fi

case "$cli" in
  *.dll) exec dotnet "$cli" image resize "$@" ;;
  *) exec "$cli" image resize "$@" ;;
esac
