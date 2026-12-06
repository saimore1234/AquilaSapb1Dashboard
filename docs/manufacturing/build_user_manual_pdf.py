"""Builds Aquila_SAP_B1_Portal_Complete_Manufacturing_User_Manual.pdf from the Markdown source next to it.

    python build_user_manual_pdf.py

The Markdown file is the single source. This script understands only the small subset the manual uses:
# / ## / ### headings, paragraphs, - and 1. lists, | tables |, > call-outs, ``` code blocks, ![caption](image) and
{{diagrams}} / ```diagram:NAME placeholders. Diagrams are drawn here as vector graphics (they are diagrams, not screenshots).
"""
import os
import re
import sys
from datetime import date

from reportlab.lib import colors
from reportlab.lib.enums import TA_LEFT
from reportlab.lib.pagesizes import A4
from reportlab.lib.styles import ParagraphStyle
from reportlab.lib.units import cm
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.platypus import (BaseDocTemplate, Frame, Image, KeepTogether, PageBreak, PageTemplate, Paragraph, Preformatted,
                                Spacer, Table, TableStyle)
from reportlab.platypus.tableofcontents import TableOfContents
from reportlab.graphics.shapes import Drawing, Group, Line, Polygon, Rect, String

HERE = os.path.dirname(os.path.abspath(__file__))
SOURCE = os.path.join(HERE, 'Aquila_SAP_B1_Portal_Complete_Manufacturing_User_Manual.md')
OUTPUT = os.path.join(HERE, 'Aquila_SAP_B1_Portal_Complete_Manufacturing_User_Manual.pdf')
VERSION = '1.0'
STAMP = date.today().isoformat()

# ---------------------------------------------------------------- fonts
FONTS = r'C:\Windows\Fonts'
pdfmetrics.registerFont(TTFont('Body', os.path.join(FONTS, 'arial.ttf')))
pdfmetrics.registerFont(TTFont('Body-Bold', os.path.join(FONTS, 'arialbd.ttf')))
pdfmetrics.registerFont(TTFont('Body-Italic', os.path.join(FONTS, 'ariali.ttf')))
pdfmetrics.registerFont(TTFont('Body-BoldItalic', os.path.join(FONTS, 'arialbi.ttf')))
pdfmetrics.registerFont(TTFont('Mono', os.path.join(FONTS, 'consola.ttf')))
pdfmetrics.registerFontFamily('Body', normal='Body', bold='Body-Bold', italic='Body-Italic', boldItalic='Body-BoldItalic')

NAVY = colors.HexColor('#12355b')
BLUE = colors.HexColor('#1f6fb2')
LIGHT = colors.HexColor('#eaf1f8')
GREY = colors.HexColor('#5b6670')
LINE = colors.HexColor('#c5d0db')
WARN = colors.HexColor('#fff4e0')
NOTE = colors.HexColor('#e8f3ec')

S = {
    'body': ParagraphStyle('body', fontName='Body', fontSize=9.4, leading=13.2, spaceAfter=5, alignment=TA_LEFT),
    'h1': ParagraphStyle('h1', fontName='Body-Bold', fontSize=19, leading=23, textColor=NAVY, spaceBefore=4, spaceAfter=10),
    'h2': ParagraphStyle('h2', fontName='Body-Bold', fontSize=13, leading=17, textColor=BLUE, spaceBefore=11, spaceAfter=5),
    'h3': ParagraphStyle('h3', fontName='Body-Bold', fontSize=10.5, leading=14, textColor=NAVY, spaceBefore=8, spaceAfter=3),
    'li': ParagraphStyle('li', fontName='Body', fontSize=9.4, leading=13, leftIndent=14, bulletIndent=3, spaceAfter=2),
    'cell': ParagraphStyle('cell', fontName='Body', fontSize=7.9, leading=10),
    'cellh': ParagraphStyle('cellh', fontName='Body-Bold', fontSize=7.9, leading=10, textColor=colors.white),
    'code': ParagraphStyle('code', fontName='Mono', fontSize=8.2, leading=10.6, textColor=NAVY),
    'cap': ParagraphStyle('cap', fontName='Body-Italic', fontSize=8, leading=10, textColor=GREY, spaceAfter=8),
    'callout': ParagraphStyle('callout', fontName='Body', fontSize=9, leading=12.5),
    'toc1': ParagraphStyle('toc1', fontName='Body-Bold', fontSize=10, leading=15, leftIndent=0),
    'toc2': ParagraphStyle('toc2', fontName='Body', fontSize=8.8, leading=12, leftIndent=14),
}

PAGE_W, PAGE_H = A4
MARGIN = 1.8 * cm
FRAME_W = PAGE_W - 2 * MARGIN


# ---------------------------------------------------------------- inline markup
def inline(text):
    text = text.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')
    codes = []

    def keep(m):
        codes.append(m.group(1))
        return f'\x00{len(codes) - 1}\x00'

    text = re.sub(r'`([^`]+)`', keep, text)
    text = re.sub(r'\*\*(.+?)\*\*', r'<b>\1</b>', text)
    text = re.sub(r'(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?![\w*])', r'<i>\1</i>', text)
    return re.sub(r'\x00(\d+)\x00', lambda m: f'<font name="Mono" color="#12355b">{codes[int(m.group(1))]}</font>', text)


# ---------------------------------------------------------------- diagrams
def wrap(text, width, font='Body', size=8):
    words, lines, cur = text.split(), [], ''
    for w in words:
        t = (cur + ' ' + w).strip()
        if pdfmetrics.stringWidth(t, font, size) <= width or not cur:
            cur = t
        else:
            lines.append(cur)
            cur = w
    return lines + [cur]


def arrow(d, x1, y1, x2, y2):
    d.add(Line(x1, y1, x2, y2, strokeColor=GREY, strokeWidth=1.1))
    dx, dy = x2 - x1, y2 - y1
    n = (dx * dx + dy * dy) ** 0.5 or 1
    ux, uy = dx / n, dy / n
    px, py = -uy, ux
    d.add(Polygon([x2, y2, x2 - 6 * ux + 3 * px, y2 - 6 * uy + 3 * py, x2 - 6 * ux - 3 * px, y2 - 6 * uy - 3 * py], fillColor=GREY, strokeColor=GREY))


def box(d, x, y, w, h, text, kind='step'):
    fill, stroke = {'step': (LIGHT, BLUE), 'place': (colors.HexColor('#eeeeee'), GREY), 'end': (NOTE, colors.HexColor('#3a7d54')),
                    'warn': (WARN, colors.HexColor('#c07a00'))}[kind]
    d.add(Rect(x, y, w, h, rx=5, ry=5, fillColor=fill, strokeColor=stroke, strokeWidth=1))
    lines = wrap(text, w - 8)
    lh = 9.5
    top = y + h / 2 + (len(lines) - 1) * lh / 2 - 3
    for i, ln in enumerate(lines):
        d.add(String(x + w / 2, top - i * lh, ln, fontName='Body', fontSize=8, fillColor=NAVY, textAnchor='middle'))


def chain(nodes, per_row=4, title=None):
    """Nodes snake left-to-right then right-to-left; (text, kind) tuples."""
    bw, bh, gx, gy = 112, 44, 24, 30
    rows = [nodes[i:i + per_row] for i in range(0, len(nodes), per_row)]
    width = per_row * bw + (per_row - 1) * gx
    top = 22 if title else 4
    height = len(rows) * bh + (len(rows) - 1) * gy + top + 4
    d = Drawing(width, height)
    if title:
        d.add(String(0, height - 12, title, fontName='Body-Bold', fontSize=9, fillColor=NAVY))
    centres = []
    for r, row in enumerate(rows):
        y = height - top - bh - r * (bh + gy)
        for c, (text, kind) in enumerate(row):
            col = c if r % 2 == 0 else per_row - 1 - c
            x = col * (bw + gx)
            box(d, x, y, bw, bh, text, kind)
            centres.append((x, y))
    for i in range(len(centres) - 1):
        (x1, y1), (x2, y2) = centres[i], centres[i + 1]
        if abs(y1 - y2) < 1:
            if x2 > x1:
                arrow(d, x1 + bw, y1 + bh / 2, x2, y2 + bh / 2)
            else:
                arrow(d, x1, y1 + bh / 2, x2 + bw, y2 + bh / 2)
        else:
            arrow(d, x1 + bw / 2, y1, x2 + bw / 2, y2 + bh)
    return d


def tree_multilevel():
    d = Drawing(FRAME_W, 190)
    bw, bh = 130, 36
    box(d, FRAME_W / 2 - bw / 2, 150, bw, bh, 'FG-001  Finished product (work order)', 'end')
    kids = [(FRAME_W * 0.22, 80, 'SF-001  Semi-finished x 1', 'step'), (FRAME_W * 0.78, 80, 'RM-003  Raw material 0.5 KG', 'place')]
    for cx, y, t, k in kids:
        box(d, cx - bw / 2, y, bw, bh, t, k)
        arrow(d, FRAME_W / 2, 150, cx, y + bh)
    leaves = [(FRAME_W * 0.08, 'RM-001  2 KG'), (FRAME_W * 0.36, 'RM-002  1 KG')]
    for cx, t in leaves:
        box(d, cx - 55, 8, 110, bh, t, 'place')
        arrow(d, FRAME_W * 0.22, 80, cx, 8 + bh)
    d.add(String(FRAME_W * 0.5, 20, 'ON: SF-001 is replaced by RM-001 and RM-002 in one work order.', fontName='Body-Italic', fontSize=8, fillColor=GREY))
    d.add(String(FRAME_W * 0.5, 8, 'OFF: SF-001 stays one component (received from its own work order).', fontName='Body-Italic', fontSize=8, fillColor=GREY))
    return d


DIAGRAMS = {
    'full-a': ('Complete manufacturing without job cards (Method A)', lambda: chain([
        ('Create work order (Draft)', 'step'), ('Release', 'step'), ('Transfer material to WIP', 'step'), ('Issue to operation', 'step'),
        ('Consume (or backflush)', 'step'), ('Return unused material', 'step'), ('Production Entry: report good / rejected', 'step'), ('Quality inspection', 'step'),
        ('Receive finished goods (batch)', 'step'), ('Complete', 'step'), ('Closure Review + Recalculate', 'warn'), ('Close (Closed)', 'end')])),
    'full-b': ('Complete manufacturing with job cards (Method B)', lambda: chain([
        ('Create work order', 'step'), ('Release: one job card per operation', 'step'), ('Transfer material (to order or to card)', 'step'), ('Start job card', 'step'),
        ('Consume + Complete card (good / rejected)', 'step'), ('Next card starts when the previous completes', 'step'), ('Inspect where quality is required', 'step'), ('Finish (Completed)', 'step'),
        ('Receive finished goods', 'step'), ('Closure Review', 'warn'), ('Approval if required', 'warn'), ('Close (Closed)', 'end')])),
    'wo-transfer': ('Material transfer against the Work order', lambda: chain([
        ('Source warehouse', 'place'), ('Transfer', 'step'), ('WIP warehouse', 'place'), ('Issue', 'step'),
        ('Operation', 'place'), ('Consume actual', 'step'), ('Consumed', 'end'), ('Return unused (reason)', 'warn')], per_row=4)),
    'jc-transfer': ('Material transfer against the Job card', lambda: chain([
        ('Job card Material Request', 'step'), ('Store approves', 'step'), ('Transfer to the card (batch kept)', 'step'), ('Card WIP = transferred - returned - consumed', 'place'),
        ('Consume on the card or from the work order', 'step'), ('Consumed (card + batch)', 'end'), ('Return unused (reason)', 'warn')], per_row=4)),
    'no-transfer': ('No material transfer (Skip material transfer to WIP)', lambda: chain([
        ('Source warehouse', 'place'), ('Issue straight from source (batch)', 'step'), ('Consume on the work order', 'step'), ('Consumed', 'end')], per_row=4)),
    'multilevel': ('Multi-level BOM', tree_multilevel),
    'semi': ('Semi-finished manufacturing (Method C)', lambda: chain([
        ('Operation 10 reports good', 'step'), ('Output item 1 into WIP', 'place'), ('Operation 20 consumes it, reports good', 'step'), ('Output item 2 into WIP', 'place'),
        ('Last operation consumes it', 'step'), ('Finished item reported', 'step'), ('Receive finished goods', 'end')], per_row=4)),
    'mrp': ('MRP to Work Order and Purchase Request', lambda: chain([
        ('Sales order demand', 'place'), ('MRP run: demand, stock, supply, net', 'step'), ('Make / Buy / Both per line', 'step'), ('Save, Recalculate, Submit', 'step'),
        ('Approve MRP (frozen)', 'warn'), ('Make: production plan + DRAFT work order', 'end'), ('Buy: DRAFT purchase request', 'end'), ('Purchase manager approves, converts to draft PO', 'step')], per_row=4)),
    'fg-receipt': ('Finished Goods Receipt', lambda: chain([
        ('Good units reported (production entry)', 'step'), ('Final inspection not failed', 'warn'), ('Choose New or Existing batch', 'step'), ('Enter process loss (if any)', 'step'),
        ('Receive (once per report)', 'step'), ('Receipt FG-nnnnnn (Not posted to SAP)', 'end'), ('Batch origin: record input batches', 'step'), ('Recalculate Closure Review', 'warn')], per_row=4)),
    'finish-close': ('Work order Finish and Closure', lambda: chain([
        ('Production complete', 'place'), ('Finish / Complete (checks)', 'step'), ('Completed', 'end'), ('Closure Review (8 sections)', 'step'),
        ('Blockers? fix and Recalculate', 'warn'), ('Variance? request approval, approver decides', 'warn'), ('Close work order (snapshot)', 'step'), ('Closed', 'end'),
        ('Reopen (reason, approval) returns to Completed', 'warn')], per_row=3)),
}
INLINE_USED = set()


# ---------------------------------------------------------------- document
class Manual(BaseDocTemplate):
    def __init__(self, path):
        super().__init__(path, pagesize=A4, leftMargin=MARGIN, rightMargin=MARGIN, topMargin=2.2 * cm, bottomMargin=2.0 * cm,
                         title='Aquila SAP Business Hub - Complete Manufacturing User Manual', author='Aquila SAP Business Hub')
        frame = Frame(MARGIN, 2.0 * cm, FRAME_W, PAGE_H - 4.2 * cm, id='body', leftPadding=0, rightPadding=0, topPadding=0, bottomPadding=0)
        self.addPageTemplates([PageTemplate(id='cover', frames=[frame], onPage=self.cover), PageTemplate(id='body', frames=[frame], onPage=self.page)])

    @staticmethod
    def cover(canvas, doc):
        canvas.saveState()
        canvas.setFillColor(NAVY)
        canvas.rect(0, PAGE_H - 11 * cm, PAGE_W, 11 * cm, stroke=0, fill=1)
        canvas.setFillColor(colors.white)
        canvas.setFont('Body-Bold', 13)
        canvas.drawString(MARGIN, PAGE_H - 3.2 * cm, 'AQUILA SAP BUSINESS HUB')
        canvas.setFont('Body-Bold', 30)
        canvas.drawString(MARGIN, PAGE_H - 5.6 * cm, 'COMPLETE MANUFACTURING')
        canvas.drawString(MARGIN, PAGE_H - 7.0 * cm, 'USER MANUAL')
        canvas.setFont('Body', 11)
        canvas.drawString(MARGIN, PAGE_H - 9.0 * cm, 'Production Planning, BOM, Work Orders, Job Cards, Material Management,')
        canvas.drawString(MARGIN, PAGE_H - 9.7 * cm, 'Batch Traceability and Closure')
        canvas.setFillColor(NAVY)
        canvas.setFont('Body-Bold', 11)
        canvas.drawString(MARGIN, 7.2 * cm, f'Document version {VERSION}   |   {STAMP}')
        canvas.setFont('Body', 10)
        canvas.setFillColor(GREY)
        for i, t in enumerate(['Source of truth: the portal source code, its on-screen labels and its test runs.',
                               'SAP Business One is read only. Nothing described here posts to SAP.',
                               'Features that are not built are marked "Not currently available / requires development".',
                               'Screenshots are real browser captures of the portal running on made-up demonstration data.']):
            canvas.drawString(MARGIN, 6.2 * cm - i * 0.55 * cm, t)
        canvas.restoreState()

    @staticmethod
    def page(canvas, doc):
        canvas.saveState()
        canvas.setStrokeColor(LINE)
        canvas.line(MARGIN, PAGE_H - 1.7 * cm, PAGE_W - MARGIN, PAGE_H - 1.7 * cm)
        canvas.line(MARGIN, 1.6 * cm, PAGE_W - MARGIN, 1.6 * cm)
        canvas.setFont('Body', 8)
        canvas.setFillColor(GREY)
        canvas.drawString(MARGIN, PAGE_H - 1.45 * cm, 'Aquila SAP Business Hub - Complete Manufacturing User Manual')
        canvas.drawRightString(PAGE_W - MARGIN, PAGE_H - 1.45 * cm, f'Version {VERSION}')
        canvas.drawString(MARGIN, 1.15 * cm, 'SAP B1 is read only; portal records are not posted to SAP.')
        canvas.drawRightString(PAGE_W - MARGIN, 1.15 * cm, f'Page {doc.page}')
        canvas.restoreState()

    def afterFlowable(self, flowable):
        level = getattr(flowable, '_toc', None)
        if level is not None:
            text = flowable.getPlainText()
            key = f'h{abs(hash(text)) % 10 ** 8}-{self.page}'
            self.canv.bookmarkPage(key)
            self.canv.addOutlineEntry(text, key, level, 0)
            self.notify('TOCEntry', (level, text, self.page, key))


def heading(text, level):
    p = Paragraph(inline(text), S[f'h{level}'])
    if level <= 2:
        p._toc = level - 1
    return p


def col_widths(rows):
    n = max(len(r) for r in rows)
    weights = []
    for c in range(n):
        longest = max((len(r[c]) if c < len(r) else 0) for r in rows)
        words = max((max([len(w) for w in r[c].split()] or [1]) if c < len(r) else 1) for r in rows)
        weights.append(max(6, min(longest, 60)) ** 0.75 + words * 0.6)
    total = sum(weights)
    return [FRAME_W * w / total for w in weights]


def make_table(rows):
    head, body = rows[0], rows[1:]
    n = len(head)
    data = [[Paragraph(inline(c), S['cellh']) for c in head]]
    for r in body:
        r = (r + [''] * n)[:n]
        data.append([Paragraph(inline(c), S['cell']) for c in r])
    t = Table(data, colWidths=col_widths(rows), repeatRows=1)
    t.setStyle(TableStyle([
        ('BACKGROUND', (0, 0), (-1, 0), NAVY), ('VALIGN', (0, 0), (-1, -1), 'TOP'),
        ('ROWBACKGROUNDS', (0, 1), (-1, -1), [colors.white, colors.HexColor('#f5f8fb')]),
        ('GRID', (0, 0), (-1, -1), 0.4, LINE), ('LEFTPADDING', (0, 0), (-1, -1), 4), ('RIGHTPADDING', (0, 0), (-1, -1), 4),
        ('TOPPADDING', (0, 0), (-1, -1), 3), ('BOTTOMPADDING', (0, 0), (-1, -1), 3)]))
    return [t, Spacer(1, 7)]


def callout(text):
    warn = bool(re.match(r'\*\*(Limitation|Not currently|Rule|MRP approval)', text)) or 'Not currently available' in text
    t = Table([[Paragraph(inline(text), S['callout'])]], colWidths=[FRAME_W])
    t.setStyle(TableStyle([('BACKGROUND', (0, 0), (-1, -1), WARN if warn else NOTE), ('LINEBEFORE', (0, 0), (0, -1), 3, colors.HexColor('#c07a00') if warn else colors.HexColor('#3a7d54')),
                           ('LEFTPADDING', (0, 0), (-1, -1), 8), ('RIGHTPADDING', (0, 0), (-1, -1), 8), ('TOPPADDING', (0, 0), (-1, -1), 5), ('BOTTOMPADDING', (0, 0), (-1, -1), 5)]))
    return [t, Spacer(1, 7)]


def picture(caption, rel):
    path = os.path.normpath(os.path.join(HERE, rel))
    if not os.path.exists(path):
        print('missing image', path)
        return []
    from PIL import Image as PIL
    w, h = PIL.open(path).size
    scale = min(FRAME_W / w, (11.5 * cm) / h)
    img = Image(path, width=w * scale, height=h * scale)
    img.hAlign = 'CENTER'
    box_ = Table([[img]], colWidths=[FRAME_W])
    box_.setStyle(TableStyle([('BOX', (0, 0), (-1, -1), 0.6, LINE), ('ALIGN', (0, 0), (-1, -1), 'CENTER')]))
    return [KeepTogether([box_, Paragraph('Screenshot: ' + inline(caption), S['cap'])])]


def diagram_flow(key):
    title, make = DIAGRAMS[key]
    INLINE_USED.add(key)
    d = make()
    scale = min(1.0, FRAME_W / d.width)
    if scale < 1:
        d.scale(scale, scale)
        d.width *= scale
        d.height *= scale
    d.hAlign = 'CENTER'
    return [KeepTogether([Paragraph(f'<b>Diagram:</b> {inline(title)}', S['cap']), d, Spacer(1, 8)])]


def build_story(lines):
    story, i = [], 0
    while i < len(lines):
        line = lines[i].rstrip()
        if not line.strip():
            i += 1
        elif line.startswith('```'):
            tag = line[3:].strip()
            i += 1
            block = []
            while i < len(lines) and not lines[i].startswith('```'):
                block.append(lines[i].rstrip())
                i += 1
            i += 1
            if tag.startswith('diagram:'):
                story += diagram_flow(tag.split(':', 1)[1].strip())
            else:
                story += [Preformatted('\n'.join(block), S['code'], maxLineLength=95), Spacer(1, 6)]
        elif line.strip() == '{{diagrams}}':
            story.append(Paragraph('All ten workflow diagrams in one place (some also appear inside the workflow chapters where they are explained).', S['body']))
            for key in DIAGRAMS:
                story += diagram_flow(key)
            i += 1
        elif m := re.match(r'^(#{1,3}) (.+)', line):
            level = len(m.group(1))
            if level == 1 and story:
                story.append(PageBreak())
            story.append(heading(m.group(2), level))
            i += 1
        elif line.startswith('---'):
            i += 1
        elif line.startswith('|'):
            rows = []
            while i < len(lines) and lines[i].startswith('|'):
                cells = [c.strip() for c in lines[i].strip().strip('|').split('|')]
                if not all(re.fullmatch(r':?-{2,}:?', c) for c in cells):
                    rows.append(cells)
                i += 1
            story += make_table(rows)
        elif line.startswith('>'):
            text = []
            while i < len(lines) and lines[i].startswith('>'):
                text.append(lines[i][1:].strip())
                i += 1
            story += callout(' '.join(text))
        elif m := re.match(r'^!\[(.*?)\]\((.*?)\)', line):
            story += picture(m.group(1), m.group(2))
            i += 1
        elif re.match(r'^(\d+)\. ', line) or line.startswith('- '):
            while i < len(lines) and (re.match(r'^(\d+)\. ', lines[i]) or lines[i].startswith('- ')):
                cur = lines[i].rstrip()
                num = re.match(r'^(\d+)\. (.*)', cur)
                story.append(Paragraph(inline(num.group(2) if num else cur[2:]), S['li'], bulletText=(num.group(1) + '.') if num else '\u2022'))
                i += 1
            story.append(Spacer(1, 3))
        else:
            para = [line]
            i += 1
            while i < len(lines) and lines[i].strip() and not re.match(r'^(#|\||>|```|- |\d+\. |!\[|\{\{|---)', lines[i]):
                para.append(lines[i].rstrip())
                i += 1
            story.append(Paragraph(inline(' '.join(para)), S['body']))
    return story


def main():
    text = open(SOURCE, encoding='utf-8').read()
    text = text.split('\n---\n', 1)[1]   # the first block is the file's own title and rebuild note, not manual content
    toc = TableOfContents()
    toc.levelStyles = [S['toc1'], S['toc2']]
    toc.dotsMinLevel = 0
    front = [Spacer(1, 1), __import__('reportlab.platypus', fromlist=['NextPageTemplate']).NextPageTemplate('body'), PageBreak(),
             Paragraph('Table of contents', S['h1']), toc, PageBreak()]
    story = front + build_story(text.splitlines())
    doc = Manual(OUTPUT)
    doc.multiBuild(story)
    print('written', OUTPUT)


if __name__ == '__main__':
    sys.exit(main())
