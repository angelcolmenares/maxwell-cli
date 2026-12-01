import zipfile, sys
from xml.sax.saxutils import escape
def col(n):
    s=""
    while n: n,r=divmod(n-1,26); s=chr(65+r)+s
    return s
def cell(ref, v=None, f=None, shared=None, s=False):
    attrs = f' r="{ref}"' + (' t="str"' if (isinstance(v,str) and f) else (' t="inlineStr"' if isinstance(v,str) else ''))
    inner = ""
    if f is not None or shared:
        if shared: si, ref_range, master = shared; inner += f'<f t="shared" si="{si}"' + (f' ref="{ref_range}">{escape(f)}</f>' if master else '/>')
        else: inner += f'<f>{escape(f)}</f>'
    if isinstance(v,str) and not f: inner += f'<is><t>{escape(v)}</t></is>'
    elif v is not None: inner += f'<v>{escape(str(v))}</v>'
    return f'<c{attrs}>{inner}</c>'
def sheet(rows):
    out=['<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>']
    for r, cells in rows: out.append(f'<row r="{r}">'+"".join(cells)+'</row>')
    out.append('</sheetData></worksheet>'); return "".join(out)
# Sheet1: prices
parts=[("CPU","AMD Ryzen 9 9950X3D",584,114),("Board","Asus ProArt X870E",550,109),("Ram","Kingston FURY 64GB",1380,278)]
rows1=[(1,[cell("A1","Component"),cell("B1","Name"),cell("C1","Price"),cell("D1","Import"),cell("E1","Total")])]
for i,(a,b,c,d) in enumerate(parts, start=2):
    rows1.append((i,[cell(f"A{i}",a),cell(f"B{i}",b),cell(f"C{i}",c),cell(f"D{i}",d),cell(f"E{i}",c+d,f"C{i}+D{i}")]))
n=len(parts)+1
rows1.append((n+1,[cell(f"A{n+1}","Totals"),cell(f"C{n+1}",sum(p[2] for p in parts),f"SUM(C2:C{n})"),cell(f"D{n+1}",sum(p[3] for p in parts),f"SUM(D2:D{n})"),cell(f"E{n+1}",sum(p[2]+p[3] for p in parts),f"SUM(E2:E{n})")]))
rows1.append((n+3,[cell(f"A{n+3}","Dólar"),cell(f"C{n+3}",3800)]))
rows1.append((n+4,[cell(f"A{n+4}","Total $"),cell(f"C{n+4}",3800*sum(p[2]+p[3] for p in parts),f"E{n+1}*C{n+3}")]))
# Sheet2: daily compounding, 731 rows, shared formulas like Excel writes
rate=5; rows2=[(1,[cell("A1","Capital"),cell("B1",rate),cell("G1","Saldo"),cell("H1","Interes"),cell("I1","Final")])]
a=1275.0; last=731; fsum=0
for r in range(2,last+1):
    b=rate*a/100/365; c=a+b; d=100 if (r-1)%30==0 else None
    e=a+(d or 0); f=rate*e/100/365; g=f+e; fsum+=f
    m = r==2
    acell = cell("A2",a) if r==2 else cell("A3",a,"C2",("0",f"A3:A{last}",True)) if r==3 else cell(f"A{r}",a,None,("0",f"A3:A{last}",False))
    cells=[acell,
           cell(f"B{r}",b,"$B$1*A2/100/365" if m else None,("1",f"B2:B{last}",m)),
           cell(f"C{r}",c,"B2+A2" if m else None,("2",f"C2:C{last}",m)),
           cell(f"D{r}",d) if d else "",
           cell(f"E{r}",e,"A2+D2" if m else None,("3",f"E2:E{last}",m)),
           cell(f"F{r}",f,"$B$1*E2/100/365" if m else None,("4",f"F2:F{last}",m)),
           cell(f"G{r}",g,"F2+E2" if m else None,("5",f"G2:G{last}",m))]
    if r==2: cells += [cell("H2",0,f"SUM(F2:F{last})"),cell("I2",0,f"G{last}")]
    rows2.append((r,[x for x in cells if x])); a=g
s1=sheet(rows1); s2=sheet(rows2)
with zipfile.ZipFile(sys.argv[1],"w",zipfile.ZIP_DEFLATED) as z:
    z.writestr("[Content_Types].xml",'<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>')
    z.writestr("_rels/.rels",'<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>')
    z.writestr("xl/workbook.xml",'<?xml version="1.0"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/><sheet name="Sheet2" sheetId="2" r:id="rId2"/></sheets></workbook>')
    z.writestr("xl/_rels/workbook.xml.rels",'<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/></Relationships>')
    z.writestr("xl/worksheets/sheet1.xml",s1); z.writestr("xl/worksheets/sheet2.xml",s2)
print("ok")
