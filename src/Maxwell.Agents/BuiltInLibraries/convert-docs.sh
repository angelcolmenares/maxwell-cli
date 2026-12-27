#!/usr/bin/env bash
# ---
# description: Convert documents (files or whole folders) to Markdown files on disk - PDF, Word, PowerPoint, Excel, HTML, EPUB, notebooks, zip - so you can grep them and read them without converting again. Only what changed since the last run is converted. Never touches the documents.
# timeout: 600
# ---
# Usage: convert-docs.sh [-o DIR] [-r] [--overwrite] PATH...
#
#   PATH         Documents and folders of them: a folder means the documents directly in it; with -r,
#                all below, keeping the subfolders in the output.
#   -o, --out DIR  The folder for the Markdown. Default: <folder>-md next to a single folder; next to
#                each document when only files are given. It can't be a source folder.
#   -r, --recursive  Subfolders too.
#   --overwrite  Convert again what's up to date.
#
# informe.pdf becomes informe.pdf.md (the original extension stays, so two documents never clash). Sheets
# are converted in full (every row). A .md newer than its document is "up to date" and skipped, so run it
# again after documents change and only those are converted. .msg, audio and scanned PDFs need markitdown
# installed. A password-protected PDF fails here unless the user set MAXWELL_PDF_PASSWORD for Maxwell -
# tell the user to run /convert in the chat, which asks for the password.
#
# Output: one line per document ("docs/a.pdf  → docs-md/a.pdf.md  (12 pages, 48,210 chars, 1.2s)"),
# then a summary. Exit code 0 when none failed, 1 when some did (their lines say why), 2 for a usage error.
#
# Example: convert-docs.sh docs              → docs-md/
#          convert-docs.sh -r -o knowledge/ contracts/ manuals/
#          convert-docs.sh docs/report.pdf   → docs/report.pdf.md

set -u

# The Maxwell that started this library (MAXWELL_CLI), else maxwell-cli on the PATH.
cli="${MAXWELL_CLI:-maxwell-cli}"
case "${OSTYPE:-}" in
  msys* | cygwin*) cli="${cli//\\//}" ;;
esac

if [ -z "${MAXWELL_CLI:-}" ] && ! command -v maxwell-cli >/dev/null 2>&1; then
  echo "convert-docs.sh: can't find Maxwell: run this from a Maxwell agent (which sets MAXWELL_CLI) or put maxwell-cli on the PATH" >&2
  exit 2
fi

case "$cli" in
  *.dll) exec dotnet "$cli" convert "$@" ;;
  *) exec "$cli" convert "$@" ;;
esac
