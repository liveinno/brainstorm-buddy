#!/usr/bin/env python3
"""Build the BrainstormBuddy DOCX and PDF manuals with Microsoft Word.

On Windows with Python 3.10+ and desktop Microsoft Word, run from the repository root:
    py docs/manuals/build_manuals_bb.py --user-only
This reads the checked-in RU/EN fragments and screenshots directly and writes both
versioned DOCX/PDF pairs beside this script, without touching the administrator manual.
Set MANUAL_DATE=YYYY-MM-DD to reproduce a release's edition date. Word's layout
depends on its version and installed fonts; binary output is not guaranteed identical.
"""

from __future__ import annotations

import argparse
import html
import importlib.util
import os
from pathlib import Path
import shutil
import subprocess
import re
import sys
import struct
import tempfile
import zipfile
from xml.etree import ElementTree
from datetime import date
from typing import Iterable, Sequence

from stitch_content import check_sources, user_chapters

PRODUCT = "BrainstormBuddy"
PUBLISHER = "Aigens"
WEBSITE = "https://aigens.ru/"
SUPPORT = "support@aigens.ru"
YEAR = "2026"
BASE = Path(__file__).resolve().parent
SCREENSHOTS = BASE / "screenshots" / "bb"


def _read_product_version() -> str:
    """Use the same project version as packaging/build-installer.sh.

    MANUAL_VERSION=… overrides it so the guides can be prepared before the
    version bump lands in the snapshot. Without the override an unreadable
    or missing <Version> fails loud — no silent fallback.
    """
    forced = os.environ.get("MANUAL_VERSION")
    if forced:
        return forced
    props = BASE.parent.parent / "BrainstormBuddy" / "BrainstormBuddy.csproj"
    try:
        text = props.read_text(encoding="utf-8-sig")
    except OSError as ex:
        raise SystemExit(f"ОШИБКА: не прочитан {props} ({ex}) — версия руководств не определена") from ex
    match = re.search(r"<Version>\s*([^<\s]+)\s*</Version>", text)
    if not match:
        raise SystemExit(f"ОШИБКА: не найден <Version> в {props} — версия руководств не определена")
    return match.group(1)


MONTHS_RU = (
    "января", "февраля", "марта", "апреля", "мая", "июня",
    "июля", "августа", "сентября", "октября", "ноября", "декабря",
)
MONTHS_EN = (
    "January", "February", "March", "April", "May", "June",
    "July", "August", "September", "October", "November", "December",
)


def _edition_date(lang: str = "ru") -> str:
    """Дата редакции документа: MANUAL_DATE=ГГГГ-ММ-ДД либо сегодняшняя локальная."""
    raw = os.environ.get("MANUAL_DATE", "").strip()
    if raw:
        try:
            edition = date.fromisoformat(raw)
        except ValueError as ex:
            raise SystemExit("MANUAL_DATE must be a valid date: YYYY-MM-DD") from ex
        year, month, day = edition.year, edition.month, edition.day
    else:
        today = date.today()
        year, month, day = today.year, today.month, today.day
    if lang == "en":
        return f"{MONTHS_EN[month - 1]} {day}, {year}"
    return f"{day} {MONTHS_RU[month - 1]} {year} г."


VERSION = _read_product_version()
EDITION_DATE = _edition_date()
EDITION_DATE_EN = _edition_date("en")
USER_STEM = f"Руководство_пользователя_BrainstormBuddy_{VERSION}"
ADMIN_STEM = f"Руководство_администратора_BrainstormBuddy_{VERSION}"
USER_STEM_EN = f"BrainstormBuddy_User_Guide_{VERSION}"


class Html:
    """Small, deliberately boring HTML component set used by both manuals."""
    def __init__(self, figure_word: str = "Рисунок") -> None:
        self.figure_number = 0
        self.figure_word = figure_word

    @staticmethod
    def p(text: str) -> str:
        return f"<p>{html.escape(str(text))}</p>"

    @staticmethod
    def h2(text: str) -> str:
        return f"<h2>{html.escape(str(text))}</h2>"

    @staticmethod
    def h3(text: str) -> str:
        return f"<h3>{html.escape(str(text))}</h3>"

    @staticmethod
    def ul(items: Iterable[str]) -> str:
        return "<ul>" + "".join(f"<li>{html.escape(str(x))}</li>" for x in items) + "</ul>"

    @staticmethod
    def ol(items: Iterable[str]) -> str:
        return "<ol>" + "".join(f"<li>{html.escape(str(x))}</li>" for x in items) + "</ol>"

    @staticmethod
    def table(headers: Sequence[str], rows: Iterable[Sequence[object]]) -> str:
        head = "".join(f"<th>{html.escape(str(x))}</th>" for x in headers)
        body = "".join(
            "<tr>" + "".join(f"<td>{html.escape(str(x))}</td>" for x in row) + "</tr>"
            for row in rows
        )
        return f"<table><thead><tr>{head}</tr></thead><tbody>{body}</tbody></table>"

    @staticmethod
    def callout(kind: str, title: str, text: str) -> str:
        safe_kind = kind if kind in {"info", "warn", "danger", "success"} else "info"
        return (
            f'<div class="callout {safe_kind}"><div class="callout-title">'
            f"{html.escape(str(title))}</div><div>{html.escape(str(text))}</div></div>"
        )

    def img(self, filename: str, caption: str, size: str = "wide") -> str:
        path = SCREENSHOTS / filename
        if not path.is_file():
            raise FileNotFoundError(f"Required screenshot is missing: {path}")
        safe_size = size if size in {"wide", "medium", "small"} else "wide"
        with path.open("rb") as stream:
            header = stream.read(24)
        if len(header) < 24 or header[:8] != b"\x89PNG\r\n\x1a\n":
            raise ValueError(f"Screenshot must be a PNG: {path}")
        source_width, source_height = struct.unpack(">II", header[16:24])
        max_width, max_height = {
            "wide": (635, 673),
            "medium": (446, 537),
            "small": (295, 397),
        }[safe_size]
        scale = min(max_width / source_width, max_height / source_height, 1.0)
        width = max(1, round(source_width * scale))
        height = max(1, round(source_height * scale))
        self.figure_number += 1
        numbered_caption = f"{self.figure_word} {self.figure_number} — {caption}"
        return (
            f'<table class="figure {safe_size}"><tr><td><img src="{path.resolve().as_uri()}" '
            f'width="{width}" height="{height}" alt="{html.escape(numbered_caption, quote=True)}">'
            f'<div class="figcaption">{html.escape(numbered_caption)}</div></td></tr></table>'
        )

    @staticmethod
    def grid(items: Iterable[str]) -> str:
        def fit_to_column(fragment: str) -> str:
            def scale_image(match: re.Match[str]) -> str:
                width, height = int(match.group(1)), int(match.group(2))
                scale = min(295 / width, 397 / height, 1.0)
                return f'width="{max(1, round(width * scale))}" height="{max(1, round(height * scale))}"'

            return re.sub(r'width="(\d+)" height="(\d+)"', scale_image, fragment)

        figures = [fit_to_column(item) for item in items]
        rows = []
        for index in range(0, len(figures), 2):
            cells = figures[index:index + 2]
            if len(cells) == 1:
                cells.append("")
            rows.append("<tr>" + "".join(f"<td>{item}</td>" for item in cells) + "</tr>")
        return '<table class="figure-grid">' + "".join(rows) + "</table>"

    @staticmethod
    def kbd(text: str) -> str:
        return f'<span class="kbd">{html.escape(str(text))}</span>'

    @staticmethod
    def code(text: str) -> str:
        return f"<pre>{html.escape(str(text))}</pre>"


CSS = r"""
@page { size: A4 portrait; margin: 17mm 17mm 18mm 19mm; }
html, body { font-family: "Segoe UI", Arial, sans-serif; color: #28242a; font-size: 10.2pt; line-height: 1.42; }
body { margin: 0; }
p { margin: 0 0 7pt 0; }
h1 { color: #241f26; font-size: 23pt; line-height: 1.08; margin: 0 0 13pt 0; page-break-before: auto; page-break-after: avoid; border-bottom: 2.2pt solid #ff563e; padding-bottom: 7pt; }
h2 { color: #312a33; font-size: 15.5pt; line-height: 1.16; margin: 15pt 0 7pt 0; page-break-after: avoid; }
h3 { color: #5f4a3b; font-size: 11.5pt; margin: 11pt 0 5pt 0; page-break-after: avoid; }
ul, ol { margin: 3pt 0 9pt 19pt; padding: 0; }
li { margin: 0 0 3pt 0; }
table { border-collapse: collapse; width: 100%; margin: 7pt 0 12pt 0; font-size: 8.7pt; page-break-inside: auto; }
thead { display: table-header-group; }
tr { page-break-inside: avoid; }
th { background: #2b252d; color: white; text-align: left; padding: 6pt 6pt; border: 0.7pt solid #443c46; }
td { vertical-align: top; padding: 5pt 6pt; border: 0.7pt solid #d8d0d7; }
tbody tr:nth-child(even) td { background: #f7f3f1; }
.cover { height: 200mm; page-break-after: always; page-break-inside: avoid; color: #28242a; padding: 18mm 12mm 16mm 12mm; }
.cover-rule { width: 34mm; height: 4pt; background: #ff563e; margin: 0 0 22mm 0; }
.cover-kicker { color: #9b6418; font-size: 10pt; letter-spacing: 1.2pt; text-transform: uppercase; margin-bottom: 8mm; }
.cover h1 { color: #241f26; border: 0; padding: 0; margin: 0 0 7mm 0; font-size: 32pt; page-break-before: auto; }
.cover-subtitle { font-size: 17pt; color: #5c555a; max-width: 145mm; line-height: 1.3; }
.cover-meta { margin-top: 45mm; font-size: 10pt; color: #6c6269; }
.cover-version { color: #241f26; font-weight: 700; font-size: 12pt; }
.front { }
.front h1 { page-break-before: avoid; }
.doc-grid { width: 100%; border-collapse: separate; border-spacing: 0; }
.doc-grid td { border: 0; border-bottom: 0.6pt solid #ded6dc; padding: 6pt 3pt; }
.doc-grid td:first-child { width: 42mm; color: #6c6269; font-weight: 600; }
.toc-title { font-size: 22pt; font-weight: 700; color: #241f26; margin-bottom: 10pt; }
.toc-marker { color: #6f666d; }
.chapter { }
.callout { border-left: 4pt solid #6d91c7; background: #eef4fb; padding: 8pt 10pt; margin: 9pt 0 11pt 0; page-break-inside: avoid; }
.callout.warn { border-left-color: #dfa63d; background: #fff7e6; }
.callout.danger { border-left-color: #d94a3a; background: #fff0ee; }
.callout.success { border-left-color: #509267; background: #edf8f0; }
.callout-title { font-weight: 700; margin-bottom: 2pt; }
.figure { margin: 10pt auto 13pt auto; text-align: center; page-break-inside: avoid; }
.figure td { border: 0; padding: 0; text-align: center; vertical-align: top; }
.figure img { border: 0.7pt solid #d8d0d7; background: #ffffff; }
.figure.wide img { max-width: 168mm; max-height: 178mm; }
.figure.medium img { max-width: 118mm; max-height: 142mm; }
.figure.small img { max-width: 78mm; max-height: 105mm; }
.figcaption { font-size: 8.3pt; color: #6f666d; margin-top: 4pt; font-style: italic; }
.figure-grid { width: 100%; border: 0; margin: 7pt 0 12pt 0; page-break-inside: avoid; }
.figure-grid td { width: 50%; border: 0; padding: 4pt; text-align: center; vertical-align: top; }
.figure-grid .figure { margin: 0 auto 6pt auto; }
.figure-grid .figure img { max-width: 76mm; max-height: 102mm; }
.kbd { display: inline-block; border: 0.7pt solid #bcb4ba; background: #f5f1f3; padding: 1pt 4pt; font-family: Consolas, monospace; font-size: 8.7pt; }
pre { white-space: pre-wrap; word-wrap: break-word; background: #211d23; color: #f7f1ed; border-left: 4pt solid #ff563e; padding: 8pt 10pt; font-family: Consolas, monospace; font-size: 8.2pt; line-height: 1.3; page-break-inside: avoid; }
.smallprint { font-size: 8.3pt; color: #6f666d; }
.badge { background: #ff563e; color: white; font-weight: 700; padding: 2pt 6pt; }
.keep { page-break-inside: avoid; }
"""


def admin_chapters():
    module_name = "admin_content_bb"
    path = BASE / f"{module_name}.py"
    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Cannot load {path}")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    chapters = module.build(Html(), VERSION)
    if not isinstance(chapters, list) or not all(isinstance(x, tuple) and len(x) == 2 for x in chapters):
        raise TypeError(f"{path.name}: build(h, version) must return list[(title, html)]")
    return chapters




def cover(title: str, subtitle: str, lang: str = "ru") -> str:
    if lang == "en":
        kicker = f"{html.escape(PUBLISHER)} · official documentation"
        meta_version = f"Product version {VERSION}"
        meta_date = f"Document edition: {EDITION_DATE_EN}"
    else:
        kicker = f"{html.escape(PUBLISHER)} · официальная документация"
        meta_version = f"Версия продукта {VERSION}"
        meta_date = f"Редакция документа: {EDITION_DATE}"
    return f"""
<div class="cover">
  <div class="cover-rule"></div>
  <div class="cover-kicker">{kicker}</div>
  <h1>{html.escape(title)}</h1>
  <div class="cover-subtitle">{html.escape(subtitle)}</div>
  <div class="cover-meta">
    <div class="cover-version">{meta_version}</div>
    <div>{meta_date}</div>
    <div>© {YEAR} {html.escape(PUBLISHER)}</div>
  </div>
</div>"""


def front_matter(doc_kind: str, audience: str, purpose: str, lang: str = "ru") -> str:
    if lang == "en":
        rows = [
            ("Product", f"{PRODUCT} {VERSION}"),
            ("Document type", doc_kind),
            ("Audience", audience),
            ("Website", WEBSITE),
            ("Support", SUPPORT),
        ]
    else:
        rows = [
            ("Продукт", f"{PRODUCT} {VERSION}"),
            ("Тип документа", doc_kind),
            ("Аудитория", audience),
            ("Сайт", WEBSITE),
            ("Поддержка", SUPPORT),
        ]
    table_rows = "".join(
        f"<tr><td>{html.escape(a)}</td><td>{html.escape(b)}</td></tr>" for a, b in rows
    )
    if lang == "en":
        return f"""
<div class="front">
  <h1 style="page-break-before: always;">About this document</h1>
  <table class="doc-grid">{table_rows}</table>
  <h2>Purpose</h2>
  <p>{html.escape(purpose)}</p>
  <div class="callout info"><div class="callout-title">Source of truth</div>
  <div>This guide describes the actual user-facing and operational capabilities of BrainstormBuddy {VERSION}. Appearance may differ slightly depending on DPI, the Windows theme and connected devices.</div></div>
  <h2>Conventions</h2>
  <table><thead><tr><th>Notation</th><th>Meaning</th></tr></thead><tbody>
  <tr><td>Bold text</td><td>Name of a button, field, window or menu item.</td></tr>
  <tr><td>Monospaced text</td><td>A command, parameter, path or configuration value.</td></tr>
  <tr><td>Warning</td><td>An action with consequences for recording, data or compatibility.</td></tr>
  </tbody></table>
</div>
<div class="front" style="page-break-before: always;">
  <div class="toc-title">Contents</div>
  <p class="toc-marker">[[TOC]]</p>
</div>"""
    return f"""
<div class="front">
  <h1 style="page-break-before: always;">О документе</h1>
  <table class="doc-grid">{table_rows}</table>
  <h2>Назначение</h2>
  <p>{html.escape(purpose)}</p>
  <div class="callout info"><div class="callout-title">Источник истины</div>
  <div>Руководство описывает фактические пользовательские и эксплуатационные возможности BrainstormBuddy {VERSION}. Внешний вид может незначительно отличаться из-за DPI, темы Windows и состава устройств.</div></div>
  <h2>Условные обозначения</h2>
  <table><thead><tr><th>Обозначение</th><th>Смысл</th></tr></thead><tbody>
  <tr><td>Полужирный текст</td><td>Название кнопки, поля, окна или пункта меню.</td></tr>
  <tr><td>Моноширинный текст</td><td>Команда, параметр, путь или значение конфигурации.</td></tr>
  <tr><td>Предупреждение</td><td>Действие с последствиями для записи, данных или совместимости.</td></tr>
  </tbody></table>
</div>
<div class="front" style="page-break-before: always;">
  <div class="toc-title">Оглавление</div>
  <p class="toc-marker">[[TOC]]</p>
</div>"""


def render_html(title: str, subtitle: str, kind: str, audience: str, purpose: str, chapters,
                lang: str = "ru") -> str:
    body = [cover(title, subtitle, lang), front_matter(kind, audience, purpose, lang)]
    chapter_word = "Chapter" if lang == "en" else "Глава"
    for index, (chapter_title, chapter_html) in enumerate(chapters):
        page_break = ' style="page-break-before: always;"' if index == 0 else ""
        protected_title = re.sub(
            r"^(\d+)\. ",
            lambda match: f"{chapter_word}&nbsp;{match.group(1)}.&nbsp;",
            html.escape(chapter_title),
            count=1,
        )
        body.append(f'<section class="chapter"><h1{page_break}>{protected_title}</h1>{chapter_html}</section>')
    return (
        f'<!doctype html><html lang="{lang}"><head><meta charset="utf-8">'
        f'<title>{html.escape(title)}</title><style>{CSS}</style></head><body>'
        + "".join(body)
        + "</body></html>"
    )


def powershell_script(items: Sequence[tuple[Path, Path, Path, str]]) -> str:
    payload = []
    for source, docx, _pdf, short_title in items:
        payload.append(
            "@{Html=" + psq(str(source)) + ";Docx=" + psq(str(docx)) + ";Title=" + psq(short_title) + "}"
        )
    array = ",\n    ".join(payload)
    return f"""$ErrorActionPreference = 'Stop'
$items = @(
    {array}
)
$word = New-Object -ComObject Word.Application
$word.Visible = $false
$word.DisplayAlerts = 0
try {{
  foreach ($item in $items) {{
    $doc = $word.Documents.Open($item.Html, $false, $false)
    try {{
      foreach ($section in $doc.Sections) {{
        $section.PageSetup.TopMargin = $word.CentimetersToPoints(1.7)
        $section.PageSetup.BottomMargin = $word.CentimetersToPoints(1.8)
        $section.PageSetup.LeftMargin = $word.CentimetersToPoints(1.9)
        $section.PageSetup.RightMargin = $word.CentimetersToPoints(1.7)
        $section.PageSetup.DifferentFirstPageHeaderFooter = -1
        $header = $section.Headers.Item(1).Range
        $header.Text = 'BRAINSTORMBUDDY {VERSION}  ·  ' + $item.Title.ToUpperInvariant()
        $header.Font.Name = 'Segoe UI'
        $header.Font.Size = 7.5
        $header.Font.Color = 7368816
        $footer = $section.Footers.Item(1).Range
        $footer.Text = '© {YEAR} {PUBLISHER}   ·   '
        $footer.Font.Name = 'Segoe UI'
        $footer.Font.Size = 8
        $footer.ParagraphFormat.Alignment = 2
        $footer.Collapse(0)
        [void]$footer.Fields.Add($footer, -1, 'PAGE', $true)
      }}
      $range = $doc.Content
      if ($range.Find.Execute('[[TOC]]')) {{
        $marker = $range.Paragraphs.Item(1).Range
        $start = $marker.Start
        [void]$marker.Delete()
        $range.SetRange($start, $start)
        [void]$doc.TablesOfContents.Add($range, $true, 1, 3)
      }}
      foreach ($shape in @($doc.InlineShapes)) {{
        try {{
          if ($null -ne $shape.LinkFormat) {{
            $shape.LinkFormat.SavePictureWithDocument = $true
            $shape.LinkFormat.BreakLink()
          }}
        }} catch {{}}
      }}
      foreach ($shape in @($doc.Shapes)) {{
        try {{
          if ($null -ne $shape.LinkFormat) {{
            $shape.LinkFormat.SavePictureWithDocument = $true
            $shape.LinkFormat.BreakLink()
          }}
        }} catch {{}}
      }}
      [void]$doc.Repaginate()
      foreach ($toc in $doc.TablesOfContents) {{ [void]$toc.Update() }}
      [void]$doc.Fields.Update()
      $doc.SaveAs2($item.Docx, 16)
    }} finally {{
      $doc.Close(0)
      [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($doc)
    }}
  }}
}} finally {{
  $word.Quit()
  [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($word)
}}
"""


def export_powershell_script(items: Sequence[tuple[Path, Path]]) -> str:
    array = ",\n    ".join(
        "@{Docx=" + psq(str(docx)) + ";Pdf=" + psq(str(pdf)) + "}" for docx, pdf in items
    )
    return f"""$ErrorActionPreference = 'Stop'
$items = @(
    {array}
)
$word = New-Object -ComObject Word.Application
$word.Visible = $false
$word.DisplayAlerts = 0
try {{
  foreach ($item in $items) {{
    $doc = $word.Documents.Open($item.Docx, $false, $true)
    try {{
      [void]$doc.Repaginate()
      foreach ($toc in $doc.TablesOfContents) {{ [void]$toc.Update() }}
      [void]$doc.Fields.Update()
      $doc.ExportAsFixedFormat($item.Pdf, 17)
    }} finally {{
      $doc.Close(0)
      [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($doc)
    }}
  }}
}} finally {{
  $word.Quit()
  [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($word)
}}
"""


def stamp_docx_metadata(path: Path, title: str) -> None:
    """Set locale-independent OOXML core properties before PDF export."""
    namespaces = {
        "cp": "http://schemas.openxmlformats.org/package/2006/metadata/core-properties",
        "dc": "http://purl.org/dc/elements/1.1/",
        "dcterms": "http://purl.org/dc/terms/",
        "dcmitype": "http://purl.org/dc/dcmitype/",
        "xsi": "http://www.w3.org/2001/XMLSchema-instance",
    }
    for prefix, uri in namespaces.items():
        ElementTree.register_namespace(prefix, uri)
    core_name = "docProps/core.xml"
    replacement = path.with_suffix(".metadata.docx")
    with zipfile.ZipFile(path, "r") as source:
        core = ElementTree.fromstring(source.read(core_name))

        def set_text(prefix: str, name: str, value: str) -> None:
            tag = f"{{{namespaces[prefix]}}}{name}"
            element = core.find(tag)
            if element is None:
                element = ElementTree.SubElement(core, tag)
            element.text = value

        set_text("dc", "title", title)
        set_text("dc", "subject", f"{PRODUCT} {VERSION}")
        set_text("dc", "creator", PUBLISHER)
        set_text("cp", "lastModifiedBy", PUBLISHER)
        set_text("cp", "keywords", f"{PRODUCT}; BrainstormBuddy; руководство; {VERSION}")
        core_bytes = ElementTree.tostring(core, encoding="utf-8", xml_declaration=True)
        with zipfile.ZipFile(replacement, "w") as target:
            for member in source.infolist():
                target.writestr(member, core_bytes if member.filename == core_name else source.read(member.filename))
    replacement.replace(path)


def psq(value: str) -> str:
    return "'" + value.replace("'", "''") + "'"


def _stable_copy(pdf: Path, stable_name: str, out_dir: Path | None) -> Path:
    """Кладёт копию PDF под стабильным именем (без версии) в out_dir либо рядом с PDF."""
    target = (out_dir if out_dir is not None else pdf.parent) / stable_name
    shutil.copy2(pdf, target)
    return target


def build(languages: tuple[str, ...], *, include_admin: bool, keep_html: bool,
          out_dir: Path | None) -> None:
    if os.name != "nt":
        raise SystemExit("Microsoft Word COM build is supported only on Windows")
    check_sources(languages)
    documents = []
    counts = []
    for lang in languages:
        en = lang == "en"
        chapters = user_chapters(lang, Html("Figure" if en else "Рисунок"))
        counts.append(len(chapters))
        title = "User Guide" if en else "Руководство пользователя"
        body = render_html(
            title,
            "Meetings, chat, memory and assistant tools" if en else
            "Совещания, чат, память и инструменты ассистента",
            title,
            "BrainstormBuddy users" if en else "Пользователи BrainstormBuddy",
            "Set up the assistant, run a meeting and control where your data goes." if en else
            "Настройте ассистента, проведите встречу и выберите, как использовать её данные.",
            chapters, lang=lang,
        )
        documents.append((USER_STEM_EN if en else USER_STEM, title, body,
                          f"BrainstormBuddy_User_Guide_{lang.upper()}.pdf"))
    if len(set(counts)) > 1:
        raise ValueError(f"User guides have different chapter counts: {dict(zip(languages, counts))}")
    if include_admin:
        title = "Руководство администратора"
        chapters = admin_chapters()
        if len(chapters) < 9:
            raise ValueError("Administrator manual content is incomplete")
        body = render_html(title, "Развёртывание, конфигурация, сопровождение и диагностика",
                           title, "Системные администраторы, инженеры сопровождения и специалисты ИБ",
                           "Воспроизводимое развёртывание и сопровождение BrainstormBuddy в управляемой среде Windows.",
                           chapters)
        documents.append((ADMIN_STEM, title, body, None))

    # Convert only fresh temp files. An old release artifact must not mask a failed export.
    with tempfile.TemporaryDirectory(prefix="bb-manuals-", dir=BASE) as tmp_name:
        tmp = Path(tmp_name)
        jobs = []
        for stem, title, body, _ in documents:
            source = tmp / f"{stem}.html"
            source.write_text(body, encoding="utf-8-sig")
            jobs.append((source, tmp / f"{stem}.docx", tmp / f"{stem}.pdf", title))
        ps1 = tmp / "convert.ps1"

        def run_word(script: str) -> None:
            ps1.write_text(script, encoding="utf-8-sig")
            subprocess.run(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass",
                            "-File", str(ps1)], check=True, cwd=BASE)

        run_word(powershell_script(jobs))
        for _, docx, _, title in jobs:
            stamp_docx_metadata(docx, title)
        run_word(export_powershell_script([(docx, pdf) for _, docx, pdf, _ in jobs]))
        for _, docx, pdf, _ in jobs:
            for path in (docx, pdf):
                if not path.is_file() or path.stat().st_size < 20_000:
                    raise RuntimeError(f"Missing or incomplete Word output: {path}")
        if out_dir is not None:
            out_dir.mkdir(parents=True, exist_ok=True)
        for (source, docx, pdf, _), (_, _, _, alias) in zip(jobs, documents):
            for path in (docx, pdf):
                path.replace(BASE / path.name)
                print(BASE / path.name)
            if keep_html:
                source.replace(BASE / source.name)
            if alias:
                print(_stable_copy(BASE / pdf.name, alias, out_dir))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep-html", action="store_true", help="keep intermediate HTML beside the manuals")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--user-only", action="store_true", help="publish both user guides, not the administrator manual (default)")
    mode.add_argument("--en", action="store_true", help="publish only the English user guide")
    mode.add_argument("--all", action="store_true", help="also rebuild the Russian administrator manual")
    parser.add_argument("--out-dir", type=Path, help="directory for stable-name user PDFs (default: beside versioned PDFs)")
    args = parser.parse_args()
    build(("en",) if args.en else ("ru", "en"), include_admin=args.all,
          keep_html=args.keep_html, out_dir=args.out_dir)


if __name__ == "__main__":
    main()
