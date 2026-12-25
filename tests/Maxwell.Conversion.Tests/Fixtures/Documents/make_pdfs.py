"""Makes the PDF fixtures (needs reportlab and Pillow): python3 make_pdfs.py"""
from reportlab.lib.pagesizes import letter
from reportlab.platypus import SimpleDocTemplate, Paragraph, Spacer, Table, ListFlowable, ListItem, PageBreak
from reportlab.lib.styles import getSampleStyleSheet
from reportlab.pdfgen import canvas
from PIL import Image, ImageDraw

# report.pdf: title (document metadata too), headings, a paragraph, a bullet list, a table, two pages.
st = getSampleStyleSheet()
SimpleDocTemplate("report.pdf", pagesize=letter, title="Informe Trimestral", invariant=1).build([
    Paragraph("Informe Trimestral", st["Title"]),
    Paragraph("Resumen", st["Heading1"]),
    Paragraph("Los ingresos crecieron un 12% y los costos se mantuvieron estables durante el trimestre, "
              "con mejoras en todas las regiones y un aumento sostenido de clientes nuevos.", st["BodyText"]),
    Paragraph("Puntos clave", st["Heading2"]),
    ListFlowable([ListItem(Paragraph("Nuevos clientes en Bogotá", st["BodyText"])),
                  ListItem(Paragraph("Lanzamiento de la versión 2", st["BodyText"]))], bulletType="bullet"),
    Spacer(1, 12),
    Table([["Región", "T2", "T3"], ["Norte", "10", "12"], ["Sur", "8", "9"]]),
    PageBreak(),
    Paragraph("Anexo", st["Heading1"]),
    Paragraph("Texto del anexo.", st["BodyText"]),
])

# columns.pdf: a heading across the page, then two columns - the left one read first -
# with "conver-" / "sion" hyphenated across lines.
c = canvas.Canvas("columns.pdf", pagesize=letter, invariant=1)
c.setFont("Helvetica-Bold", 18); c.drawString(72, 720, "Two Columns")
c.setFont("Helvetica", 10)
left = ["The left column comes first. It", "talks about document conver-", "sion and keeps going down", "to the end of the column."]
right = ["The right column comes second.", "It is read after the left one,", "even though its lines sit at", "the same height on the page."]
# Written column by column, as LaTeX and word processors do (PDF readers use the order text is written in).
for i, l in enumerate(left): c.drawString(72, 690 - i * 13, l)
for i, r in enumerate(right): c.drawString(320, 690 - i * 13, r)
c.showPage(); c.save()

# scanned.pdf: a page that is only an image (no text layer).
img = Image.new("RGB", (600, 200), "white"); ImageDraw.Draw(img).text((20, 80), "SCANNED TEXT", fill="black"); img.save("/tmp/scan.png")
c = canvas.Canvas("scanned.pdf", pagesize=letter, invariant=1); c.drawImage("/tmp/scan.png", 50, 500, 500, 160); c.showPage(); c.save()
print("ok")

# The protected copies of report.pdf are made with qpdf (not by this script):
#   qpdf --encrypt s3cret owner-pw 256 -- report.pdf report-locked.pdf                       (open password, AES-256)
#   qpdf --allow-weak-crypto --encrypt s3cret owner-pw 128 --use-aes=n -- report.pdf report-locked-rc4.pdf   (RC4)
#   qpdf --encrypt "" owner-pw 256 --extract=n --print=none --modify=none -- report.pdf report-restricted.pdf  (permissions only)
