"""Prepare v2.0 desktop application assets, multi-resolution Windows .ico,
Inno Setup wizard bitmaps, clean pre-indexed chunked RAG corpus (stripped of
markdown/header noise), clean 2026-2027 calendar, and seeded live FSMVU announcements.
"""

from __future__ import annotations

import hashlib
import html as html_lib
import json
import re
import shutil
import unicodedata
import urllib.parse
import urllib.request
from datetime import datetime
from pathlib import Path
from typing import Any

from PIL import Image, ImageDraw
from pypdf import PdfReader

ROOT = Path(__file__).resolve().parent.parent
INVENTORY_PATH = ROOT / "00_envanter" / "kaynak_envanteri.json"
CALENDAR_PATH = ROOT / "data" / "akademik_takvim_2026_2027.json"
SOURCES_ROOT = ROOT / "01_NotDefteri_Kaynaklari"

DESKTOP_ROOT = ROOT / "desktop_app"
ASSETS_DIR = DESKTOP_ROOT / "Assets"
WWWROOT_ASSETS = DESKTOP_ROOT / "wwwroot" / "assets"
INSTALLER_DIR = DESKTOP_ROOT / "installer"
PREBUILT_DIR = DESKTOP_ROOT / "PrebuiltData"
SOURCE_LOGO = ASSETS_DIR / "fsmvu-logo.png" if (ASSETS_DIR / "fsmvu-logo.png").is_file() else WWWROOT_ASSETS / "fsmvu-logo.png"

ARTICLE_RE = re.compile(
    r"(?:^|\n)\s*((?:MADDE|Madde|GEÇİCİ MADDE|Geçici Madde|EK MADDE|Ek Madde)\s+\d+[^\n]{0,90})",
    re.MULTILINE,
)

HIGHER_ED_WHITELIST = [
    "2547", "yuksekogretim", "ogrenci", "onlisans", "on lisans", "lisansustu",
    "yatay gecis", "dikey gecis", "dgs", "yks", "osym", "burs", "kayit dondurma",
    "azami sure", "askeralma", "diploma", "mezuniyet", "cift anadal", "yandal",
    "yaz okulu", "yaz ogretimi", "akademik takvim", "butunleme", "mazeret sinav",
    "ders kayit", "kayit yenileme", "final sinav", "sinav takvim", "ek yerlestirme",
    "ozel yetenek", "yabanci uyruklu", "uluslararasi ogrenci", "muafiyet", "intibak",
    "staj", "disiplin", "tek ders", "ek sinav", "hazirlik", "erasmus", "farabi", "mevlana",
]

NOISE_BLACKLIST = [
    "tarim urunleri", "lisansli depoculuk", "gumruk", "ithalat", "ihracat",
    "vergi usul", "sozlesmeli bilisim personeli", "sozlesmeli personel alim",
    "ogretim elemani alim", "ogretim uyesi alim", "personel alim ilani",
    "sozlu sinav tarihleri", "buyukelciligi", "uruguay", "azerbaycan", "tunus",
    "misir hukumeti", "nizami gencevi", "arapca hat sanati", "ibero-amerikan",
    "guneyde surdurulebilir", "turk patent", "stratejik plan", "organizasyon semasi",
    "ihale ilani", "dogrudan temin", "milli emlak", "enerji piyasasi",
    "bankacilik duzenleme", "sermaye piyasasi", "taninmis uluslararasi yayinevi",
    "yayinevi beyani", "akademik tesvik", "docentlik basvuru", "radyoaktif atik",
]


def norm_tr_ascii(s: str) -> str:
    s = (s or "").replace("İ", "i").replace("I", "ı").lower()
    tr_map = str.maketrans("çğıöşüâîû", "cgiosuaiu")
    return re.sub(r"\s+", " ", s.translate(tr_map)).strip()


def is_higher_ed_relevant(title: str, summary: str, board: str) -> bool:
    hay = norm_tr_ascii(f"{title} {summary}")
    if not hay:
        return False
    if any(bad in hay for bad in NOISE_BLACKLIST):
        return False
    if board == "Öğrenci İşleri":
        return True
    return any(good in hay for good in HIGHER_ED_WHITELIST)


def clean_extracted_text(text: str) -> str:
    text = unicodedata.normalize("NFC", text or "")
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    text = text.replace("/i.dot", "i").replace("\u00a0", " ")
    text = re.sub(r"[ \t]+", " ", text)
    text = re.sub(r"\n{3,}", "\n\n", text)
    return text.strip()


def strip_emojis(text: str) -> str:
    return re.sub(r"[\U0001F300-\U0001FAFF\u2600-\u27BF\uFE0F]", "", text or "")


def make_clean_card_summary(raw_text: str, title: str) -> str:
    """Produce a clean, human-readable card preview free of Markdown/URL/PDF header/breadcrumb clutter."""
    lines = [ln.strip() for ln in raw_text.splitlines() if ln.strip()]
    cleaned_lines: list[str] = []

    for ln in lines:
        if ln.startswith("#") or ln.startswith("---"):
            continue
        if re.match(r"^[-*]\s*\*\*(?:Resmî|Kaynak|Mevzuat|İndirme|Senkronizasyon|Kategori|URL)", ln, re.IGNORECASE):
            continue
        if re.match(r"^[-*]\s*(?:Senkronizasyon|İndirme|Resmî Kaynak)\s+Tarihi\s*:", ln, re.IGNORECASE):
            continue
        ln = strip_emojis(ln)
        ln = re.sub(r"\*\*([^*]+)\*\*", r"\1", ln)
        ln = re.sub(r"https?://\S+", "", ln)
        ln = re.sub(r"^FSMVÜ\s*\|\s*[^.\n]{2,65}", "", ln, flags=re.IGNORECASE)
        ln = re.sub(r"<<\s*[^.\n]{2,65}", "", ln)
        ln = re.sub(r"^(?:Sayfa\s*)?\d+\s*/\s*\d+\s*", "", ln, flags=re.IGNORECASE)
        ln = re.sub(
            r"^(?:Senato|Mütevelli Heyet)\s+Karar\s+Tarih\s+ve\s+Sayısı\s*:\s*[^\n]{0,60}",
            "",
            ln,
            flags=re.IGNORECASE,
        )
        ln = re.sub(r"\s+", " ", ln).strip()
        if len(ln) < 12:
            continue
        cleaned_lines.append(ln)
        if sum(len(x) for x in cleaned_lines) > 550:
            break

    joined = " ".join(cleaned_lines)
    m_purpose = re.search(r"(?:Bu\s+(?:Yönetmeliğin|Yönergenin|Esasların|Kılavuzun)\s+amacı|MADDE\s*1\s*[-–:])", joined, re.IGNORECASE)
    if m_purpose and m_purpose.start() < 280:
        joined = joined[m_purpose.start() :]
    joined = re.sub(r"^(?:Görev Tanımı\s+Direktörümüzün Mesajı\s+|Banka Bilgileri\s+Banka Hesap Bilgileri\s+Tümer Banka Hesap Bilgileri\s+|Akademik Takvim(?:\s+20\d{2}-20\d{2}\s+Akademik Takvim)+\s*)", "", joined, flags=re.IGNORECASE)
    joined = re.sub(r"\s+", " ", joined).strip()
    if len(joined) > 240:
        joined = joined[:240].rsplit(" ", 1)[0].strip() + "…"
    return joined or f"{title} — Resmî FSMVÜ mevzuat ve prosedür belgesi."


def generate_icons_and_bitmaps() -> None:
    ASSETS_DIR.mkdir(parents=True, exist_ok=True)
    WWWROOT_ASSETS.mkdir(parents=True, exist_ok=True)
    INSTALLER_DIR.mkdir(parents=True, exist_ok=True)

    if SOURCE_LOGO.resolve() != (ASSETS_DIR / "fsmvu-logo.png").resolve():
        shutil.copy2(SOURCE_LOGO, ASSETS_DIR / "fsmvu-logo.png")
    if SOURCE_LOGO.resolve() != (WWWROOT_ASSETS / "fsmvu-logo.png").resolve():
        shutil.copy2(SOURCE_LOGO, WWWROOT_ASSETS / "fsmvu-logo.png")

    logo = Image.open(SOURCE_LOGO).convert("RGBA")
    ico_sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
    logo.save(ASSETS_DIR / "fsmvu.ico", format="ICO", sizes=ico_sizes)

    small_bg = Image.new("RGB", (55, 58), (255, 255, 255))
    small_logo = logo.resize((50, 50), Image.Resampling.LANCZOS)
    small_bg.paste(small_logo, (2, 4), small_logo)
    small_bg.save(INSTALLER_DIR / "wizard_small.bmp", format="BMP")

    w, h = 164, 314
    sidebar = Image.new("RGB", (w, h), (11, 53, 64))
    draw = ImageDraw.Draw(sidebar)
    top_rgb, mid_rgb, bot_rgb = (15, 76, 92), (11, 53, 64), (10, 15, 20)
    for y in range(h):
        t = y / max(1, h - 1)
        if t < 0.45:
            k = t / 0.45
            c = tuple(int(top_rgb[i] + (mid_rgb[i] - top_rgb[i]) * k) for i in range(3))
        else:
            k = (t - 0.45) / 0.55
            c = tuple(int(mid_rgb[i] + (bot_rgb[i] - mid_rgb[i]) * k) for i in range(3))
        draw.line([(0, y), (w, y)], fill=c)

    draw.rectangle([(0, h - 9), (w, h - 5)], fill=(197, 160, 89))
    draw.rectangle([(0, h - 5), (w, h)], fill=(217, 45, 58))

    disc_size = 114
    disc_x, disc_y = (w - disc_size) // 2, 48
    draw.ellipse([(disc_x - 3, disc_y - 3), (disc_x + disc_size + 3, disc_y + disc_size + 3)], fill=(255, 255, 255))
    sidebar.paste(logo.resize((disc_size, disc_size), Image.Resampling.LANCZOS), (disc_x, disc_y), logo.resize((disc_size, disc_size), Image.Resampling.LANCZOS))
    sidebar.save(INSTALLER_DIR / "wizard_sidebar.bmp", format="BMP")
    print("[OK] Generated icons and installer graphics")


def chunk_text(text: str, page_num: int, max_chars: int = 1050, overlap: int = 120) -> list[dict[str, Any]]:
    """Article-aware hierarchical chunker: flushes buffer cleanly on MADDE / section boundaries
    so articles are never merged with mislabeled headings."""
    chunks: list[dict[str, Any]] = []
    if not text:
        return chunks

    # Split at article headings first so each MADDE begins a fresh block
    article_split = re.compile(
        r"(?=(?:^|\n)\s*(?:MADDE|Madde|GEÇİCİ MADDE|Geçici Madde|EK MADDE|Ek Madde)\s+\d+)",
        re.MULTILINE,
    )
    raw_sections = [s.strip() for s in article_split.split(text) if s.strip()]
    buf, current_heading = "", ""

    def flush(content: str, heading: str) -> None:
        cleaned = content.strip()
        if len(cleaned) >= 40:
            chunks.append({"page": page_num, "heading": heading[:120], "text": cleaned})

    for section in raw_sections:
        paragraphs = [p.strip() for p in re.split(r"\n{2,}", section) if p.strip()]
        for para in paragraphs:
            m = ARTICLE_RE.search(para)
            is_new_article = bool(m)
            is_new_md_heading = para.startswith("#")

            if is_new_article or is_new_md_heading:
                if buf:
                    flush(buf, current_heading)
                    buf = ""
                current_heading = (
                    m.group(1).strip() if m else para.lstrip("#").strip()[:120]
                )

            if len(buf) + len(para) + 2 <= max_chars:
                buf = f"{buf}\n\n{para}" if buf else para
            else:
                if buf:
                    flush(buf, current_heading)
                    tail = buf[-overlap:].lstrip() if len(buf) > overlap else buf
                    buf = f"{tail}\n\n{para}"
                else:
                    buf = para
                while len(buf) > max_chars + 180:
                    cut = buf.rfind(" ", 0, max_chars)
                    if cut < max_chars // 2:
                        cut = max_chars
                    flush(buf[:cut], current_heading)
                    buf = buf[max(0, cut - overlap) :].strip()

    if buf:
        flush(buf, current_heading)
    return chunks


def build_preindexed_corpus() -> None:
    PREBUILT_DIR.mkdir(parents=True, exist_ok=True)
    inventory = json.loads(INVENTORY_PATH.read_text(encoding="utf-8"))
    calendar = json.loads(CALENDAR_PATH.read_text(encoding="utf-8"))

    # Remove legacy 2026/2027 typo warning (user fixed it on official calendar)
    calendar["known_notice"] = ""
    for ev in calendar.get("events", []):
        ev["has_typo_warning"] = False
        ev["warning_note"] = ""
    CALENDAR_PATH.write_text(json.dumps(calendar, ensure_ascii=False, indent=2), encoding="utf-8")

    documents: list[dict[str, Any]] = []
    all_chunks: list[dict[str, Any]] = []
    faqs: list[dict[str, str]] = []

    items = inventory.get("items", []) if isinstance(inventory, dict) else inventory
    for idx, item in enumerate(items, start=1):
        rel_path = item.get("file") or item.get("relative_path") or ""
        rel_path_norm = rel_path.replace("\\", "/")
        abs_path = ROOT / rel_path_norm if rel_path_norm else Path()
        if not rel_path_norm or not abs_path.is_file():
            continue

        doc_id = item.get("id") or f"official_{idx:03d}"
        ext = abs_path.suffix.lower()
        title = item.get("title") or abs_path.stem
        category = item.get("category_label") or item.get("category") or "Genel"
        url = item.get("source_url") or ""
        notebook_name = item.get("ready_file") or abs_path.name

        try:
            bundled_rel = abs_path.relative_to(SOURCES_ROOT).as_posix()
        except ValueError:
            bundled_rel = abs_path.name

        doc_chunks: list[dict[str, Any]] = []
        page_count = 1
        raw_full = ""

        if ext == ".pdf":
            reader = PdfReader(str(abs_path))
            page_count = len(reader.pages)
            parts: list[str] = []
            for p_idx, page in enumerate(reader.pages, start=1):
                raw = clean_extracted_text(page.extract_text() or "")
                if raw:
                    parts.append(raw)
                    doc_chunks.extend(chunk_text(raw, p_idx))
            raw_full = "\n".join(parts)
        else:
            raw_full = clean_extracted_text(abs_path.read_text(encoding="utf-8", errors="ignore"))
            doc_chunks.extend(chunk_text(raw_full, 1))
            if "sikca_sorulan_sorular" in abs_path.name.lower():
                blocks = re.split(r"\n#{2,3}\s+", raw_full)
                for block in blocks[1:]:
                    lines = [ln.strip() for ln in block.splitlines() if ln.strip()]
                    if len(lines) >= 2:
                        q = re.sub(r"^\d+\.\s*", "", lines[0]).strip()
                        a = " ".join(lines[1:]).strip()
                        faqs.append({"question": q, "answer": a, "docId": doc_id})

        summary = make_clean_card_summary(raw_full, title)

        documents.append(
            {
                "id": doc_id,
                "title": title,
                "category": category,
                "fileType": ext.lstrip(".").upper(),
                "relativePath": bundled_rel,
                "notebookFilename": notebook_name,
                "sourceUrl": url,
                "sizeBytes": abs_path.stat().st_size,
                "pageCount": page_count,
                "chunkCount": len(doc_chunks),
                "isUserAdded": False,
                "isAnnouncement": False,
                "addedAt": datetime.now().strftime("%Y-%m-%d"),
                "summary": summary,
            }
        )

        for c_idx, ch in enumerate(doc_chunks, start=1):
            all_chunks.append(
                {
                    "id": f"{doc_id}_c{c_idx:04d}",
                    "docId": doc_id,
                    "docTitle": title,
                    "category": category,
                    "fileType": ext.lstrip(".").upper(),
                    "relativePath": bundled_rel,
                    "sourceUrl": url,
                    "isUserAdded": False,
                    "isAnnouncement": False,
                    "page": ch["page"],
                    "heading": ch["heading"],
                    "text": ch["text"],
                }
            )

    corpus = {
        "version": "1.0.0",
        "generatedAt": datetime.now().strftime("%Y-%m-%d %H:%M"),
        "documentCount": len(documents),
        "chunkCount": len(all_chunks),
        "faqCount": len(faqs),
        "documents": documents,
        "chunks": all_chunks,
        "faqs": faqs,
    }

    (PREBUILT_DIR / "preindexed_corpus.json").write_text(json.dumps(corpus, ensure_ascii=False), encoding="utf-8")
    (PREBUILT_DIR / "akademik_takvim_2026_2027.json").write_text(json.dumps(calendar, ensure_ascii=False), encoding="utf-8")
    print(f"[OK] Built clean v2.0 corpus: {len(documents)} docs, {len(all_chunks)} chunks, {len(faqs)} FAQs")


def fetch_url_text(url: str) -> str:
    req = urllib.request.Request(url, headers={"User-Agent": "FSMVU-Mevzuat-Asistani/1.0"})
    with urllib.request.urlopen(req, timeout=18) as resp:
        return resp.read().decode("utf-8", errors="ignore")


def decode_entities_deep(raw: str) -> str:
    out = raw or ""
    for _ in range(3):
        nxt = html_lib.unescape(out)
        if nxt == out:
            break
        out = nxt
    return unicodedata.normalize("NFC", out)


def strip_html(raw: str) -> str:
    s = re.sub(r"<(script|style)[^>]*>.*?</\1>", " ", raw, flags=re.IGNORECASE | re.DOTALL)
    s = re.sub(r"<(br|p|div|li|tr|h[1-6])[^>]*>", "\n", s, flags=re.IGNORECASE)
    s = re.sub(r"<[^>]+>", " ", s)
    return clean_extracted_text(decode_entities_deep(s))


def extract_div_by_class(raw_html: str, class_sub: str) -> str:
    """Extract full inner HTML of the first <div> matching class_sub using balanced div depth."""
    m = re.search(rf'<div\b[^>]*class=["\'][^"\']*{re.escape(class_sub)}[^"\']*["\'][^>]*>', raw_html, re.I | re.S)
    if not m:
        return ""
    start = m.end()
    depth = 1
    for tm in re.finditer(r"<(/?)div\b[^>]*>", raw_html[start:], re.I):
        if tm.group(1) == "/":
            depth -= 1
        else:
            depth += 1
        if depth == 0:
            return raw_html[start : start + tm.start()]
    return raw_html[start : start + 40000]


def sanitize_announcement_html(raw_html: str, base_url: str) -> str:
    if not raw_html:
        return ""
    s = re.sub(r"<(script|style|iframe|object|embed|form|noscript)[^>]*>.*?</\1>", "", raw_html, flags=re.I | re.S)
    s = re.sub(r'\son\w+\s*=\s*(["\']).*?\1', "", s, flags=re.I | re.S)
    s = re.sub(r"<div[^>]*fsm-page-news-navigation[^>]*>[\s\S]*$", "", s, flags=re.I)
    s = re.sub(
        r'\s(?:style|width|height|border|cellpadding|cellspacing|align|valign|bgcolor)\s*=\s*(["\']).*?\1',
        "",
        s,
        flags=re.I,
    )

    def _rewrite_anchor(m: re.Match[str]) -> str:
        href_raw = decode_entities_deep(m.group(2)).strip()
        inner = m.group(4)
        if not href_raw or href_raw.lower().startswith(("javascript:", "data:", "vbscript:")):
            return inner
        abs_url = urllib.parse.urljoin(base_url, href_raw)
        if not abs_url.lower().startswith(("http://", "https://")):
            return inner
        plain_inner = re.sub(r"\s+", " ", re.sub(r"<[^>]+>", " ", decode_entities_deep(inner))).strip()
        is_file = abs_url.lower().endswith((".pdf", ".docx", ".doc", ".xlsx")) or plain_inner.upper() == "PDF"
        cls = ' class="ann-file-link"' if is_file else ""
        disp = "PDF Belgesi" if plain_inner.upper() == "PDF" else inner
        return f'<a{cls} href="{html_lib.escape(abs_url, quote=True)}" target="_blank" rel="noopener noreferrer">{disp}</a>'

    s = re.sub(r'<a\b[^>]*?href\s*=\s*(["\'])([^"\']+)\1([^>]*)>(.*?)</a>', _rewrite_anchor, s, flags=re.I | re.S)

    def _rewrite_img(m: re.Match[str]) -> str:
        src_raw = html_lib.unescape(m.group(2)).strip()
        if src_raw.lower().startswith("data:"):
            return ""
        abs_src = urllib.parse.urljoin(base_url, src_raw)
        if not abs_src.lower().startswith(("http://", "https://")):
            return ""
        return f'<img src="{html_lib.escape(abs_src, quote=True)}" referrerpolicy="no-referrer" loading="lazy" />'

    s = re.sub(r'<img\b[^>]*?src\s*=\s*(["\'])([^"\']+)\1[^>]*/?>', _rewrite_img, s, flags=re.I | re.S)
    s = re.sub(r"<p[^>]*>(?:\s|&nbsp;|&#160;|<br\s*/?>)*</p>", "", s, flags=re.I)
    return s.strip()


def html_to_structured_text(raw_html: str, base_url: str) -> str:
    if not raw_html:
        return ""
    s = re.sub(r"<(script|style|noscript)[^>]*>.*?</\1>", " ", raw_html, flags=re.I | re.S)
    s = re.sub(r"<div[^>]*fsm-page-news-navigation[^>]*>[\s\S]*$", "", s, flags=re.I)

    def _link_to_text(m: re.Match[str]) -> str:
        href_raw = html_lib.unescape(m.group(2)).strip()
        label = re.sub(r"\s+", " ", re.sub(r"<[^>]+>", " ", html_lib.unescape(m.group(3)))).strip()
        abs_url = urllib.parse.urljoin(base_url, href_raw)
        if abs_url.lower().endswith(".pdf") or label.upper() == "PDF":
            return f"{label} ({abs_url})"
        return label

    s = re.sub(r'<a\b[^>]*href\s*=\s*(["\'])([^"\']+)\1[^>]*>(.*?)</a>', _link_to_text, s, flags=re.I | re.S)

    def _row_to_pipe(m: re.Match[str]) -> str:
        cells = [
            re.sub(r"\s+", " ", re.sub(r"<[^>]+>", " ", html_lib.unescape(c))).strip()
            for c in re.findall(r"<t[hd]\b[^>]*>(.*?)</t[hd]>", m.group(1), flags=re.I | re.S)
        ]
        cells = [c for c in cells if c]
        return ("\n| " + " | ".join(cells) + " |\n") if cells else "\n"

    s = re.sub(r"<tr\b[^>]*>(.*?)</tr>", _row_to_pipe, s, flags=re.I | re.S)
    s = re.sub(r"<(br|p|div|li|h[1-6])[^>]*>", "\n", s, flags=re.I)
    s = re.sub(r"<[^>]+>", " ", s)
    s = html_lib.unescape(s)
    s = re.sub(r"Bir Önceki Duyuruyu Oku[\s\S]*$", "", s, flags=re.I)
    return clean_extracted_text(s)


def build_clean_ann_summary(raw_html: str, title: str) -> str:
    without_tables = re.sub(r"<table\b[^>]*>.*?</table>", " ", raw_html, flags=re.I | re.S)
    text = re.sub(r"\s+", " ", strip_html(without_tables)).strip()
    if len(text) < 25:
        text = re.sub(r"\s+", " ", strip_html(raw_html)).strip()
    text = re.sub(r"^(?:FATİH SULTAN MEHMET VAKIF ÜNİVERSİTESİ|ÖĞRETİM ELEMANI ALIMI [A-ZÇĞİÖŞÜ\s]{8,80})\s*", "", text)
    text = re.sub(r"Bir Önceki Duyuruyu Oku.*$", "", text, flags=re.I).strip()
    if len(text) > 220:
        text = text[:220].rsplit(" ", 1)[0].strip() + "…"
    return text or title


def seed_live_announcements() -> None:
    """Seed latest live FSMVU (Ogrenci Isleri + Genel), YOK, and Resmi Gazete notices with rich HTML."""
    seen_paths: set[str] = set()
    seen_titles: set[str] = set()
    discovered: list[tuple[str, str, str]] = []

    for base_url, board, limit in [
        ("https://ogrenci.fsm.edu.tr/", "Öğrenci İşleri", 15),
        ("https://www.fsm.edu.tr/", "FSMVÜ Genel", 10),
    ]:
        try:
            page = fetch_url_text(base_url)
            added = 0
            for href, inner in re.findall(r'<a[^>]+href=["\']([^"\']*\/duyuru\/[^"\']+)["\'][^>]*>(.*?)</a>', page, re.I | re.S):
                full_url = urllib.parse.urljoin(base_url, html_lib.unescape(href).strip()).split("?")[0]
                path_key = urllib.parse.urlparse(full_url).path.rstrip("/").lower()
                title = re.sub(r"\s+", " ", re.sub(r"<[^>]+>", " ", html_lib.unescape(inner))).strip()
                title_key = title.lower()
                if len(title) < 6 or path_key in seen_paths or title_key in seen_titles:
                    continue
                seen_paths.add(path_key)
                seen_titles.add(title_key)
                discovered.append((full_url, title, board))
                added += 1
                if added >= limit:
                    break
        except Exception as exc:
            print(f"[WARN] Could not crawl {base_url}: {exc}")

    items: list[dict[str, Any]] = []
    for url, fallback_title, board in discovered:
        try:
            detail = fetch_url_text(url)
            t_m = re.search(r'class=["\'][^"\']*fsm-page-news-title[^"\']*["\'][^>]*>(.*?)</div>', detail, re.I | re.S)
            title = re.sub(r"\s+", " ", strip_html(t_m.group(1))) if t_m else fallback_title

            d_m = re.search(r'class=["\'][^"\']*fsm-page-news-date[^"\']*["\'][^>]*>(.*?)</div>', detail, re.I | re.S)
            date_disp = re.sub(r"\s+", " ", strip_html(d_m.group(1))) if d_m else ""

            iso_m = re.search(r"(20\d{2}-\d{2}-\d{2})", url)
            date_iso = iso_m.group(1) if iso_m else datetime.now().strftime("%Y-%m-%d")
            if not date_disp:
                date_disp = date_iso

            c_m = re.search(r'class=["\'][^"\']*fsm-page-news-category[^"\']*["\'][^>]*>(.*?)</div>', detail, re.I | re.S)
            cat = re.sub(r"\s+", " ", strip_html(c_m.group(1))) if c_m else board

            body_html = extract_div_by_class(detail, "fsm-page-news-content")
            nav_pos = body_html.lower().find("fsm-page-news-navigation")
            if nav_pos > 0:
                body_html = body_html[:nav_pos]

            pdfs = list(dict.fromkeys(urllib.parse.urljoin(url, html_lib.unescape(p)) for p in re.findall(r'href=["\']([^"\']+\.pdf[^"\']*)["\']', body_html, re.I)))
            sanitized_html = sanitize_announcement_html(body_html, url)
            body_text = html_to_structured_text(body_html, url) or title
            if pdfs:
                names = [Path(urllib.parse.unquote(urllib.parse.urlparse(u).path)).name for u in pdfs]
                body_text += "\n\nEkli Resmî PDF Belgeleri:\n- " + "\n- ".join(names)

            summary = build_clean_ann_summary(body_html, title)
            if not is_higher_ed_relevant(title, summary, board):
                continue
            if not sanitized_html:
                sanitized_html = f"<p>{html_lib.escape(body_text).replace(chr(10), '<br/>')}</p>"

            ann_id = "ann_" + hashlib.sha256(url.encode("utf-8")).hexdigest()[:10]
            items.append(
                {
                    "id": ann_id,
                    "title": title,
                    "dateDisplay": date_disp,
                    "dateIso": date_iso,
                    "sourceBoard": board,
                    "category": cat or board,
                    "url": url,
                    "summary": summary,
                    "content": body_text,
                    "htmlContent": sanitized_html,
                    "attachmentPdfUrls": pdfs,
                    "fetchedAt": datetime.now().strftime("%Y-%m-%d %H:%M"),
                }
            )
        except Exception:
            continue

    # Also seed latest YOK announcements
    try:
        yok_url = "https://www.yok.gov.tr/tr/announcements"
        yok_page = fetch_url_text(yok_url)
        yok_seen: set[str] = set()
        today_iso = datetime.now().strftime("%Y-%m-%d")
        today_disp = datetime.now().strftime("%d.%m.%Y")
        for href, inner in re.findall(r'<a[^>]+href=["\']([^"\']*\/tr\/announcements\/[^"\'?#]+)["\'][^>]*>(.*?)</a>', yok_page, re.I | re.S):
            if len(yok_seen) >= 6:
                break
            full_u = urllib.parse.urljoin(yok_url, html_lib.unescape(href).strip()).split("?")[0]
            t = re.sub(r"\s+", " ", re.sub(r"<[^>]+>", " ", html_lib.unescape(inner))).strip()
            if len(t) < 10 or full_u in yok_seen:
                continue
            if not is_higher_ed_relevant(t, "", "YÖK"):
                continue
            yok_seen.add(full_u)
            ann_id = "yok_" + hashlib.sha256(full_u.encode("utf-8")).hexdigest()[:10]
            date_m = re.search(r"(\d{2}\.\d{2}\.20\d{2})", t)
            yok_disp = date_m.group(1) if date_m else "Güncel"
            yok_iso = f"{yok_disp[6:10]}-{yok_disp[3:5]}-{yok_disp[0:2]}" if date_m else ""
            rich = f'<p>{html_lib.escape(t)}</p><p><a class="ann-file-link" href="{html_lib.escape(full_u, quote=True)}" target="_blank" rel="noopener noreferrer">YÖK Resmî Duyurusunu Aç</a></p>'
            items.append(
                {
                    "id": ann_id,
                    "title": unicodedata.normalize("NFC", t),
                    "dateDisplay": yok_disp,
                    "dateIso": yok_iso,
                    "sourceBoard": "YÖK",
                    "category": "Yükseköğretim Kurulu (YÖK)",
                    "url": full_u,
                    "summary": unicodedata.normalize("NFC", f"YÖK Resmî Duyurusu — {t}"),
                    "content": unicodedata.normalize("NFC", f"{t}\nKaynak: {full_u}"),
                    "htmlContent": rich,
                    "attachmentPdfUrls": [],
                    "fetchedAt": datetime.now().strftime("%Y-%m-%d %H:%M"),
                }
            )
    except Exception as exc:
        print(f"[WARN] Could not seed YOK announcements: {exc}")

    items.sort(key=lambda x: (x["sourceBoard"] != "Öğrenci İşleri", x["dateIso"]), reverse=False)
    items.sort(key=lambda x: x["dateIso"], reverse=True)
    cache = {"lastSyncAt": datetime.now().strftime("%d.%m.%Y %H:%M"), "items": items}
    (PREBUILT_DIR / "announcements_seed.json").write_text(json.dumps(cache, ensure_ascii=False), encoding="utf-8")
    print(f"[OK] Seeded {len(items)} rich-HTML live announcements into announcements_seed.json")


if __name__ == "__main__":
    generate_icons_and_bitmaps()
    build_preindexed_corpus()
    seed_live_announcements()
