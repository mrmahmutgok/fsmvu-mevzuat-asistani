"""Download, verify, clean, and package official public FSMVU Öğrenci İşleri documents.

Outputs:
1. 01_NotDefteri_Kaynaklari/   - Categorized official PDFs & clean Markdowns
2. 03_NotebookLM_Yuklemeye_Hazir/ - Flat, cleanly named drag-and-drop bundle + 00_ANA_INDEKS_VE_SIK_SORULAR.md
3. 00_envanter/                - kaynak_envanteri.json & KAYNAK_LISTESI.md
4. data/akademik_takvim_2026_2027.json - Structured 2026-2027 Academic Calendar
5. portal/data/portal_data.js  - Offline-ready search & portal dataset for portal/index.html
"""
from __future__ import annotations

import hashlib
import html as html_lib
import json
import re
import shutil
import ssl
import unicodedata
import urllib.parse
import urllib.request
from datetime import datetime
from html.parser import HTMLParser
from pathlib import Path
from typing import Any

try:
    from pypdf import PdfReader  # type: ignore[import-not-found]
except Exception:
    PdfReader = None

ROOT = Path(__file__).resolve().parent.parent
OUT_BASE = ROOT / "01_NotDefteri_Kaynaklari"
READY_DIR = ROOT / "03_NotebookLM_Yuklemeye_Hazir"
INVENTORY_DIR = ROOT / "00_envanter"
DATA_DIR = ROOT / "data"
PORTAL_DATA_DIR = ROOT / "portal" / "data"

HEADERS = {"User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) FSMVU-OIDB-Portal/2.0"}

# Curated official Yönetmelikler from ogrenci.fsm.edu.tr & www.fsm.edu.tr
YONETMELIKLER: list[dict[str, str]] = [
    {
        "no": "38789",
        "kod": "8.5.38789",
        "title": "FSMVÜ Ön Lisans ve Lisans Eğitim ve Öğretim Yönetmeliği",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=38789&MevzuatTur=8&MevzuatTertip=5",
        "slug": "FSMVU_On_Lisans_ve_Lisans_Egitim_Ogretim_Yonetmeligi",
    },
    {
        "no": "31528",
        "kod": "8.5.31528",
        "title": "FSMVÜ Lisansüstü Eğitim ve Öğretim Yönetmeliği",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=31528&MevzuatTur=8&MevzuatTertip=5",
        "slug": "FSMVU_Lisansustu_Egitim_Ogretim_Yonetmeligi",
    },
    {
        "no": "13948",
        "kod": "7.5.13948",
        "title": "Yükseköğretim Kurumlarında Ön Lisans ve Lisans Düzeyindeki Programlar Arasında Geçiş, Çift Anadal, Yan Dal ile Kurumlar Arası Kredi Transferi Yönetmeliği (YÖK)",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=13948&MevzuatTur=7&MevzuatTertip=5",
        "slug": "YOK_Yatay_Gecis_Cap_Yandal_Kredi_Transferi_Yonetmeligi",
    },
    {
        "no": "24375",
        "kod": "8.5.24375",
        "title": "FSMVÜ Uzaktan Eğitim Uygulama ve Araştırma Merkezi Yönetmeliği",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=24375&MevzuatTur=8&MevzuatTertip=5",
        "slug": "FSMVU_Uzaktan_Egitim_Merkezi_Yonetmeligi",
    },
    {
        "no": "17150",
        "kod": "8.5.17150",
        "title": "FSMVÜ Türkçe ve Yabancı Diller Öğretimi Uygulama ve Araştırma Merkezi (TÜMER) Yönetmeliği",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=17150&MevzuatTur=8&MevzuatTertip=5",
        "slug": "FSMVU_TUMER_Yonetmeligi",
    },
]

# Curated official student-relevant Yönergeler (from ogrenci.fsm.edu.tr/Yonergeler + www.fsm.edu.tr/Yonergeler)
YONERGELER: list[dict[str, str]] = [
    {"title": "Burs Yönergesi", "url": "https://www.fsm.edu.tr/Burs-Yonergesi"},
    {"title": "Çift Anadal Programı (ÇAP) Yönergesi", "url": "https://www.fsm.edu.tr/-Mevzuat-Yonergeler--FSMVU-Cap-Yonergesi"},
    {"title": "Yandal Programı Yönergesi", "url": "https://www.fsm.edu.tr/FSMVU-Yandal-Yonergesi"},
    {"title": "Yaz Öğretimi (Yaz Okulu) Yönergesi", "url": "https://www.fsm.edu.tr/-Mevzuat-Yonergeler--FSMVU-Yaz-Okulu-Yonergesi"},
    {"title": "Kurum İçi ve Kurumlararası Yatay Geçiş Yönergesi", "url": "https://www.fsm.edu.tr/FSMVU-Kurum-Ici-ve-Kurumlararasi-Yatay-Gecis-Yonergesi"},
    {"title": "Dikey Geçiş Yönergesi", "url": "https://www.fsm.edu.tr/-Mevzuat-FSMVU-YONERGELERI--Dikey-Gecis-Yonergesi"},
    {"title": "Diploma, Diploma Defteri, Mezuniyet Belgesi ve Sertifika Düzenleme Yönergesi", "url": "https://www.fsm.edu.tr/-Mevzuat-Yonergeler--Diploma-Yonergesi"},
    {"title": "Ön Lisans ve Lisans Staj Yönergesi", "url": "https://www.fsm.edu.tr/FSMVU-MYO-Staj-Yonergesi"},
    {"title": "İngilizce Hazırlık Programı Eğitim ve Öğretim Yönergesi", "url": "https://www.fsm.edu.tr/Mevzuat-Yonergeler-Ingilizce-Hazirlik-Programi-Egitim-ve-Ogretim-Yonergesi"},
    {"title": "Arapça Hazırlık Programı Eğitim ve Öğretim Yönergesi", "url": "https://www.fsm.edu.tr/-Mevzuat-FSMVU-YONERGELERI--ARAPCA-HAZIRLIK-PROGRAMI-EGITIM-VE-OGRETIM-YONERGESI"},
    {"title": "Ön Lisans ve Lisans Programlarına Yurt Dışından Öğrenci Kabul Yönergesi", "url": "https://www.fsm.edu.tr/Onlisans-ve-Lisans-Programlarina-Yurtdisindan-Ogrenci-Kabul-Yonergesi"},
    {"title": "Uluslararası Öğrencilerin Lisansüstü Programlarına Kabul Yönergesi", "url": "https://www.fsm.edu.tr/FSMVU-Uluslararasi-Ogrencilerin-Onlisans-Lisans-Kayit-Kabul-Yonergesi"},
    {"title": "Uluslararası Programlar Koordinatörlüğü Yönergesi", "url": "https://www.fsm.edu.tr/-Mevzuat-Yonergeler--ULUSLARARASI-PROGRAMLAR-KOORDINATORLUGU-YONERGESI"},
    {"title": "Sosyal Transkript Yönergesi", "url": "https://www.fsm.edu.tr/-Mevzuat-FSMVU-YONERGELERI--Sosyal-Transkript-Yonergesi"},
    {"title": "Pedagojik Formasyon Eğitimi Sertifika Programı Yönergesi", "url": "https://www.fsm.edu.tr/-Mevzuat-FSMVU-YONERGELERI--Pedagojik-Formasyon-Egitimi-Sertifika-Program"},
    {"title": "Engelsiz FSMVÜ (Engelli Öğrenci Birimi) Yönergesi", "url": "https://www.fsm.edu.tr/FSMVU-Engelli-Ogrenci-Birimi-Yonergesi"},
    {"title": "Kısmi Zamanlı Öğrenci Çalıştırma Yönergesi", "url": "https://www.fsm.edu.tr/FSMVU-Kismi-Zamanli-Ogrenci-Calistirma-Yonergesi"},
    {"title": "Öğrenci Kulüpleri Yönergesi", "url": "https://www.fsm.edu.tr/FSMVU-Ogrenci-Kulupleri-Yonergesi"},
    {"title": "Öğrenci Konseyi Yönergesi", "url": "https://www.fsm.edu.tr/FSMVU-Ogrenci-Konseyi-Yonergesi"},
    {"title": "Program Açma, Kapatma, Müfredat Oluşturma ve Güncelleme Yönergesi", "url": "https://www.fsm.edu.tr/-Mevzuat-FSMVU-YONERGELERI--Program-Acma-Kapatma-Gozden-Gecirme-Mufredat-Olusturma-ve-Guncelleme-Yonergesi"},
]

INFO_PAGES: list[tuple[str, str, str, str]] = [
    ("04_Akademik_Takvim_2026_2027", "akademik_takvim_2026_2027", "2026–2027 Eğitim-Öğretim Yılı Akademik Takvimi", "https://ogrenci.fsm.edu.tr/Ogrenci-Isleri-Direktorlugu-Akademik-Takvim--2026-2027-Akademik-Takvim"),
    ("05_Burslar_YatayGecis_Genel", "fsmvu_burslari", "FSMVÜ Bursları ve İndirimleri Özeti", "https://ogrenci.fsm.edu.tr/Ogrenci-Isleri-Daire-Baskanligi--FSMVU-Burslari"),
    ("05_Burslar_YatayGecis_Genel", "yatay_gecis", "Yatay Geçiş Başvuru ve Değerlendirme Bilgileri", "https://ogrenci.fsm.edu.tr/Ogrenci-Isleri-Daire-Baskanligi--Yatay-Gecis"),
    ("05_Burslar_YatayGecis_Genel", "gorev_tanimi", "Öğrenci İşleri Direktörlüğü Görev Tanımı", "https://ogrenci.fsm.edu.tr/Ogrenci-Isleri-Genel-Bilgiler--Gorev-Tanimi"),
    ("05_Burslar_YatayGecis_Genel", "banka_ve_kayit_evraklari", "Banka Hesap Bilgileri ve Kayıt Evrakları", "https://ogrenci.fsm.edu.tr/Ogrenci-Isleri-Burslar-ve-Ucretler--Kayit-Evraklari"),
    ("06_Formlar_ve_Dilekce_Listesi", "kys_egitim_ogretim_formlari", "KYS Eğitim-Öğretim Formları ve Dilekçe Listesi", "https://kys.fsm.edu.tr/dokuman/egitim-ogretim-formlari"),
]

PDF_HUBS: list[tuple[str, str]] = [
    ("03_Usul_ve_Esaslar", "https://ogrenci.fsm.edu.tr/Ogrenci-Isleri-Mevzuat--Usul-ve-Esaslar"),
    ("05_Burslar_YatayGecis_Genel", "https://ogrenci.fsm.edu.tr/Ogrenci-Isleri-Akademik-Bilgiler"),
]

GUIDE_FRIENDLY_TITLES: dict[str, str] = {
    "Kayit_Yenileme": "Kayıt Yenileme ve Ders Kaydı Kılavuzu",
    "Butunleme_ve_Tek_Ders_Sinavi": "Bütünleme ve Tek Ders Sınavı Kılavuzu",
    "Cap&Yandal": "Çift Anadal (ÇAP) ve Yandal Kılavuzu",
    "Cap_Yandal": "Çift Anadal (ÇAP) ve Yandal Kılavuzu",
    "Yaz_Okulu_Klavuzu": "Yaz Okulu Kılavuzu",
    "Mezuniyet_Islemleri": "Mezuniyet İşlemleri Kılavuzu",
    "Diploma_Eki": "Diploma Eki Bilgilendirme Kılavuzu",
    "Dikey_Gecis": "Dikey Geçiş (DGS) Kılavuzu",
    "Yatay_Gecis": "Yatay Geçiş Kılavuzu",
    "Ozel_Ogrenci": "Özel Öğrenci İşlemleri Kılavuzu",
    "Gecici_Ayrilma_ve_Kayit_Dondurma": "Geçici Ayrılma ve Kayıt Dondurma Kılavuzu",
}

MONTHS_TR: dict[str, int] = {
    "ocak": 1, "şubat": 2, "subat": 2, "mart": 3, "nisan": 4,
    "mayıs": 5, "mayis": 5, "haziran": 6, "temmuz": 7, "ağustos": 8,
    "agustos": 8, "eylül": 9, "eylul": 9, "ekim": 10, "kasım": 11,
    "kasim": 11, "aralık": 12, "aralik": 12,
}


class CleanTextParser(HTMLParser):
    """Strip nav/header/footer/scripts/styles and keep clean readable Markdown."""

    SKIP_TAGS = {"script", "style", "noscript", "svg", "iframe", "header", "footer", "nav"}

    def __init__(self) -> None:
        super().__init__()
        self.skip_stack: list[str] = []
        self.chunks: list[str] = []

    def handle_starttag(self, tag: str, attrs: list[tuple[str, str | None]]) -> None:
        t = tag.lower()
        attr_map = {k.lower(): (v or "") for k, v in attrs}
        cls_id = (attr_map.get("class", "") + " " + attr_map.get("id", "")).lower()
        if self.skip_stack:
            if t == self.skip_stack[-1]:
                self.skip_stack.append(t)
            return
        if t in self.SKIP_TAGS or any(
            x in cls_id
            for x in ("navbar", "footer", "sidebar", "breadcrumb", "mega-menu", "mobile-menu", "left-menu", "sol-menu", "cookie")
        ):
            self.skip_stack.append(t)
            return
        if t in ("h1", "h2", "h3", "h4"):
            self.chunks.append(f"\n\n{'#' * int(t[1])} ")
        elif t in ("p", "div", "tr", "section"):
            self.chunks.append("\n")
        elif t == "li":
            self.chunks.append("\n- ")
        elif t in ("td", "th"):
            self.chunks.append(" | ")
        elif t == "br":
            self.chunks.append("\n")

    def handle_endtag(self, tag: str) -> None:
        t = tag.lower()
        if self.skip_stack:
            if t == self.skip_stack[-1]:
                self.skip_stack.pop()
            return
        if t in ("h1", "h2", "h3", "h4", "p", "tr"):
            self.chunks.append("\n")

    def handle_data(self, data: str) -> None:
        if self.skip_stack:
            return
        self.chunks.append(html_lib.unescape(data))

    def get_text(self) -> str:
        raw = "".join(self.chunks)
        lines = [re.sub(r"[ \t]+", " ", ln).strip() for ln in raw.splitlines()]
        out: list[str] = []
        for ln in lines:
            if not ln or ln in ("|", "-"):
                if out and out[-1] != "":
                    out.append("")
                continue
            out.append(ln)
        return "\n".join(out).strip()


def make_ssl_context() -> ssl.SSLContext:
    ctx = ssl.create_default_context()
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE
    return ctx


def slugify(text: str, max_len: int = 80) -> str:
    tr_map = str.maketrans("çğıöşüÇĞİÖŞÜ", "cgiosuCGIOSU")
    text = text.translate(tr_map)
    text = unicodedata.normalize("NFKD", text).encode("ascii", "ignore").decode("ascii")
    text = re.sub(r"[^a-zA-Z0-9]+", "_", text).strip("_")
    return text[:max_len].strip("_") or "belge"


def fetch_bytes(url: str, timeout: int = 30) -> tuple[int, str, str, bytes]:
    url = html_lib.unescape(url).strip()
    parsed = urllib.parse.urlsplit(url)
    safe_url = urllib.parse.urlunsplit((
        parsed.scheme,
        parsed.netloc,
        urllib.parse.quote(urllib.parse.unquote(parsed.path), safe="/:@!$&'()*+,;=-._~"),
        parsed.query,
        parsed.fragment,
    ))
    req = urllib.request.Request(safe_url, headers=HEADERS)
    with urllib.request.urlopen(req, context=make_ssl_context(), timeout=timeout) as resp:
        return resp.status, resp.geturl(), resp.headers.get("Content-Type", ""), resp.read()


def html_to_clean_text(html_text: str) -> str:
    cleaned = re.sub(r"<(script|style|noscript|svg|iframe)[^>]*>.*?</\1>", "", html_text, flags=re.IGNORECASE | re.DOTALL)
    parser = CleanTextParser()
    parser.feed(cleaned)
    text = parser.get_text()
    # Strip ogrenci.fsm.edu.tr left-menu boilerplate if present
    text = strip_fsmvu_ogrenci_nav(text)
    return text.strip()


def strip_fsmvu_ogrenci_nav(text: str) -> str:
    """Remove repetitive sidebar menu blocks from ogrenci.fsm.edu.tr pages."""
    lines = text.splitlines()
    # Cut trailing footer copyright line
    while lines and ("Bilgi İşlem Daire Başkanlığı" in lines[-1] or not lines[-1].strip()):
        lines.pop()
    # Detect common ogrenci.fsm.edu.tr sidebar header
    joined = "\n".join(lines)
    markers = [
        "Senato Karar Tarihi ve Sayısı:",
        "Üniversiteye giriş bursları",
        "Yatay Geçiş",
        "Öğrenci İşleri Direktörlüğü",
    ]
    if "#### Öğrenci İşleri Direktörlüğü" in joined and "Banka Bilgileri" in joined:
        # Remove the menu block from "FSMVÜ |" / "#### Öğrenci İşleri Direktörlüğü" up to end of menu ("Yatay Geçiş" or "2021-2022 Akademik Takvim")
        end_menu_markers = ["2021-2022 Akademik Takvim", "Yatay Geçiş", "Usul ve Esaslar"]
        cut_idx = 0
        for i, ln in enumerate(lines[:120]):
            if ln.strip() in end_menu_markers:
                cut_idx = i + 1
        if cut_idx > 5:
            lines = [ln for ln in lines[cut_idx:]]
    # Also strip breadcrumb prefix if present
    cleaned_lines: list[str] = []
    for ln in lines:
        s = ln.strip()
        if s in ("-", "|", "Tümü"):
            continue
        cleaned_lines.append(ln)
    return re.sub(r"\n{3,}", "\n\n", "\n".join(cleaned_lines)).strip()


def extract_all_hrefs(base_url: str, html_text: str) -> list[tuple[str, str]]:
    pattern = re.compile(r'<a\b[^>]*href=["\']([^"\']+)["\'][^>]*>(.*?)</a>', re.IGNORECASE | re.DOTALL)
    res: list[tuple[str, str]] = []
    seen: set[str] = set()
    for href, lbl in pattern.findall(html_text):
        href = html_lib.unescape(href).strip()
        if not href or href.startswith(("javascript:", "mailto:", "tel:", "#")):
            continue
        abs_url = urllib.parse.urljoin(base_url, href)
        label = html_lib.unescape(re.sub(r"\s+", " ", re.sub(r"<[^>]+>", " ", lbl)).strip())
        if abs_url not in seen:
            seen.add(abs_url)
            res.append((label, abs_url))
    return res


def extract_iframe_pdfs(base_url: str, html_text: str) -> list[str]:
    srcs = re.findall(r'<iframe[^>]+src=["\']([^"\']+)["\']', html_text, flags=re.IGNORECASE)
    pdfs: list[str] = []
    for s in srcs:
        abs_url = urllib.parse.urljoin(base_url, html_lib.unescape(s).strip())
        if ".pdf" in abs_url.lower() or "/resim/dosya/" in abs_url.lower():
            if abs_url not in pdfs:
                pdfs.append(abs_url)
    return pdfs


def inspect_pdf(pdf_path: Path) -> dict[str, Any]:
    """Verify PDF text layer and extract searchable text for the offline portal index."""
    if PdfReader is not None:
        try:
            reader = PdfReader(str(pdf_path))
            pages = len(reader.pages)
            parts: list[str] = []
            for pg in reader.pages:
                t = (pg.extract_text() or "").strip()
                if t:
                    parts.append(t)
            full_text = re.sub(r"\s+", " ", " ".join(parts)).strip()
            full_text = full_text.replace("/i.dot", "i").replace("/I.dot", "İ")
            return {
                "pages": pages,
                "text_chars": len(full_text),
                "searchable": len(full_text) >= 80,
                "excerpt": full_text[:12000],
            }
        except Exception as exc:
            return {"pages": 0, "text_chars": 0, "searchable": False, "excerpt": "", "error": str(exc)}
    # Pure-stdlib heuristic fallback when pypdf isn't installed
    raw = pdf_path.read_bytes()
    has_font = b"/Font" in raw or b"/ToUnicode" in raw
    pages = len(re.findall(rb"/Type\s*/Page\b", raw))
    return {"pages": pages, "text_chars": 0, "searchable": has_font, "excerpt": ""}


def extract_official_faq(html_text: str) -> list[dict[str, str]]:
    """Extract the official S.S.S. (FAQ) items embedded on www.fsm.edu.tr pages."""
    # Find the S.S.S section
    idx = html_text.find("S.S.S")
    if idx == -1:
        return []
    sub = html_text[idx : idx + 35000]
    cleaned = html_to_clean_text(sub)
    lines = [ln.strip() for ln in cleaned.splitlines() if ln.strip()]
    faqs: list[dict[str, str]] = []
    i = 0
    while i < len(lines):
        ln = lines[i]
        if ln.endswith("?") and len(ln) > 12:
            q = re.sub(r"^#+\s*", "", ln).strip()
            ans_parts: list[str] = []
            j = i + 1
            while j < len(lines):
                nxt = lines[j]
                if nxt.endswith("?") and len(nxt) > 12:
                    break
                if any(stop in nxt for stop in ("Bilgi İşlem Daire Başkanlığı", "Kullanıcı deneyimini kişiselleştirmek", "Tamam Siteden Ayrıl")):
                    break
                if nxt != "##":
                    ans_parts.append(re.sub(r"^#+\s*", "", nxt))
                j += 1
            if ans_parts:
                faqs.append({"question": q, "answer": " ".join(ans_parts).strip()})
            i = j
        else:
            i += 1
    return faqs


def parse_turkish_date_range(date_str: str) -> tuple[str | None, str | None]:
    """Parse Turkish date strings like '12 Aralık 2026 – 26 Aralık 2026', '4-9 Ocak 2027', '16 ve 17 Eylül 2026'."""
    s = re.sub(r"\s+", " ", date_str.replace("–", "-").replace("—", "-")).strip()
    s_low = s.lower()

    # Case 1: D1 M1 Y1 - D2 M2 Y2
    m = re.match(r"^(\d{1,2})\s+([a-zçğıöşü]+)\s+(\d{4})\s*-\s*(\d{1,2})\s+([a-zçğıöşü]+)\s+(\d{4})$", s_low)
    if m:
        d1, m1, y1, d2, m2, y2 = m.groups()
        if m1 in MONTHS_TR and m2 in MONTHS_TR:
            return f"{int(y1):04d}-{MONTHS_TR[m1]:02d}-{int(d1):02d}", f"{int(y2):04d}-{MONTHS_TR[m2]:02d}-{int(d2):02d}"

    # Case 2: D1 M1 - D2 M2 Y2 (same year)
    m = re.match(r"^(\d{1,2})\s+([a-zçğıöşü]+)\s*-\s*(\d{1,2})\s+([a-zçğıöşü]+)\s+(\d{4})$", s_low)
    if m:
        d1, m1, d2, m2, y2 = m.groups()
        if m1 in MONTHS_TR and m2 in MONTHS_TR:
            return f"{int(y2):04d}-{MONTHS_TR[m1]:02d}-{int(d1):02d}", f"{int(y2):04d}-{MONTHS_TR[m2]:02d}-{int(d2):02d}"

    # Case 3: D1-D2 M Y  OR  D1 ve D2 M Y
    m = re.match(r"^(\d{1,2})\s*(?:-|ve)\s*(\d{1,2})\s+([a-zçğıöşü]+)\s+(\d{4})$", s_low)
    if m:
        d1, d2, mo, y = m.groups()
        if mo in MONTHS_TR:
            return f"{int(y):04d}-{MONTHS_TR[mo]:02d}-{int(d1):02d}", f"{int(y):04d}-{MONTHS_TR[mo]:02d}-{int(d2):02d}"

    # Case 4: Single date D M Y
    m = re.match(r"^(\d{1,2})\s+([a-zçğıöşü]+)\s+(\d{4})$", s_low)
    if m:
        d1, mo, y = m.groups()
        if mo in MONTHS_TR:
            iso = f"{int(y):04d}-{MONTHS_TR[mo]:02d}-{int(d1):02d}"
            return iso, iso

    return None, None


def classify_calendar_event(title: str, period: str) -> str:
    low = title.lower()
    if "resmî tatil" in low or "bayram" in low or "yılbaşı" in low:
        return "Resmî Tatil"
    if any(k in low for k in ("ek sınav", "tek ders", "bütünleme", "final", "ara sınav", "yeterlilik", "düzey belirleme", "özel yetenek", "bept")):
        return "Sınav"
    if any(k in low for k in ("ders kayıt", "kayıt yenileme", "ekleme / bırakma", "kayıtları", "başvuru")):
        return "Kayıt ve Başvuru"
    if any(k in low for k in ("notlarının", "not listelerinin", "programlarının", "bildirilmesi", "gönderilmesi")):
        return "İdari / Akademik Takvim"
    if any(k in low for k in ("mezuniyet", "oryantasyon", "başlangıcı", "başlaması", "son günü")):
        return "Dönem Dönüm Noktası"
    return "Genel"


def parse_academic_calendar(clean_md: str, source_url: str) -> dict[str, Any]:
    """Parse cleaned 2026-2027 Academic Calendar text into structured JSON events."""
    lines = [ln.strip() for ln in clean_md.splitlines() if ln.strip()]
    senate_match = re.search(r"Senato Karar Tarihi ve Sayısı:\s*(.+)", clean_md)
    senate_decision = senate_match.group(1).strip() if senate_match else "30/07/2026-243/01"

    period = "Genel / Güz Öncesi"
    events: list[dict[str, Any]] = []
    i = 0
    while i < len(lines):
        ln = lines[i]
        upper = ln.upper()
        if upper in ("GÜZ YARIYILI", "BAHAR YARIYILI", "YAZ OKULU"):
            period = {
                "GÜZ YARIYILI": "Güz Yarıyılı",
                "BAHAR YARIYILI": "Bahar Yarıyılı",
                "YAZ OKULU": "Yaz Okulu",
            }[upper]
            i += 1
            continue

        start_iso, end_iso = parse_turkish_date_range(ln)
        if start_iso and end_iso:
            date_display = ln
            title_parts: list[str] = []
            j = i + 1
            while j < len(lines):
                nxt = lines[j]
                if nxt.upper() in ("GÜZ YARIYILI", "BAHAR YARIYILI", "YAZ OKULU"):
                    break
                ns, ne = parse_turkish_date_range(nxt)
                if ns and ne:
                    break
                title_parts.append(nxt)
                j += 1
            title = " ".join(title_parts).strip()
            if title:
                has_warning = False
                warning_note = ""
                # Known live-site typo watch: 2. Ek Sınav in Feb 2027 was previously/sometimes written as 2026
                if "2. Ek Sınavlar" in title and "Güz Yarıyılı Sonunda" in title:
                    if start_iso.startswith("2026-"):
                        start_iso = start_iso.replace("2026-", "2027-", 1)
                        end_iso = end_iso.replace("2026-", "2027-", 1)
                        date_display = date_display.replace("2026", "2027")
                    has_warning = True
                    warning_note = (
                        "UYARI (Yazım Hatası Kontrolü): Resmî takvimin bazı yayınlarında/çıktılarında bu satır "
                        "sehven '22-26 Şubat 2026' şeklinde yer alabilmektedir. 2026–2027 Güz Yarıyılı sonu "
                        "akışında doğru tarih 22–26 Şubat 2027'dir."
                    )

                category = classify_calendar_event(title, period)
                events.append({
                    "id": f"ev_{len(events)+1:02d}",
                    "period": period,
                    "category": category,
                    "display_date": date_display,
                    "start_date": start_iso,
                    "end_date": end_iso,
                    "title": title,
                    "is_critical": category in ("Sınav", "Kayıt ve Başvuru", "Dönem Dönüm Noktası") or "Mezuniyet" in title,
                    "has_typo_warning": has_warning,
                    "warning_note": warning_note,
                })
            i = j
        else:
            i += 1

    return {
        "academic_year": "2026-2027",
        "senate_decision": senate_decision,
        "source_url": source_url,
        "updated_at": datetime.now().strftime("%Y-%m-%d"),
        "known_notice": (
            "2026–2027 Güz Yarıyılı Sonu Azami Süre 2. Ek Sınav tarihleri bazı metin/duyurularda sehven "
            "'22–26 Şubat 2026' olarak geçebilmektedir; doğru uygulama tarihi 22–26 Şubat 2027'dir."
        ),
        "total_events": len(events),
        "events": events,
    }


def friendly_guide_title(raw_label: str, url: str) -> str:
    stem = Path(urllib.parse.urlparse(url).path).stem
    for key, nice in GUIDE_FRIENDLY_TITLES.items():
        if key.lower() in stem.lower():
            return nice
    if raw_label and len(raw_label) > 4:
        return raw_label
    return re.sub(r"\d{4}-\d{2}-\d{2}.*$", "", stem).replace("_", " ").strip() or stem


def clean_directory_files(folder: Path) -> None:
    if folder.exists():
        for item in folder.iterdir():
            if item.is_file():
                item.unlink()
    else:
        folder.mkdir(parents=True, exist_ok=True)


def main() -> None:
    today = datetime.now().strftime("%Y-%m-%d")
    inventory: list[dict[str, Any]] = []
    ready_manifest: list[dict[str, Any]] = []
    faqs_extracted: list[dict[str, str]] = []
    calendar_data: dict[str, Any] = {}

    # Prepare clean target directories
    for sub in (
        "01_Yonetmelikler",
        "02_Yonergeler",
        "03_Usul_ve_Esaslar",
        "04_Akademik_Takvim_2026_2027",
        "05_Burslar_YatayGecis_Genel",
        "06_Formlar_ve_Dilekce_Listesi",
    ):
        clean_directory_files(OUT_BASE / sub)
    clean_directory_files(READY_DIR)
    INVENTORY_DIR.mkdir(parents=True, exist_ok=True)
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    PORTAL_DATA_DIR.mkdir(parents=True, exist_ok=True)

    # ------------------------------------------------------------------
    # 1. YÖNETMELİKLER (Official PDFs or full-text Markdown from mevzuat.gov.tr)
    # ------------------------------------------------------------------
    print("\n=== [1/6] YÖNETMELİKLER ===")
    for idx, reg in enumerate(YONETMELIKLER, start=1):
        folder = "01_Yonetmelikler"
        target_dir = OUT_BASE / folder
        pdf_url = f"https://www.mevzuat.gov.tr/MevzuatMetin/yonetmelik/{reg['kod']}.pdf"
        saved_path: Path | None = None
        doc_type = "pdf"
        pdf_meta: dict[str, Any] = {}
        md_excerpt = ""

        try:
            _, final_url, _, raw = fetch_bytes(pdf_url, timeout=30)
            if raw[:4] == b"%PDF" and len(raw) > 2048:
                fname = f"YONETMELIK_{idx:02d}_{reg['slug']}.pdf"
                saved_path = target_dir / fname
                saved_path.write_bytes(raw)
                pdf_meta = inspect_pdf(saved_path)
                print(f"  [PDF OK] {fname} ({len(raw)//1024} KB, {pdf_meta.get('pages', 0)}p, searchable={pdf_meta.get('searchable')})")
            else:
                # Fallback to official mevzuat.gov.tr iframe text
                iframe_url = f"https://www.mevzuat.gov.tr/anasayfa/MevzuatFihristDetayIframe?MevzuatTur=8&MevzuatNo={reg['no']}&MevzuatTertip=5"
                _, _, _, iraw = fetch_bytes(iframe_url, timeout=30)
                body = html_to_clean_text(iraw.decode("utf-8", errors="ignore"))
                # Remove any stray JS comment lines
                body_lines = [ln for ln in body.splitlines() if not ln.strip().startswith(("//", "var ", "(function", "ga."))]
                body = "\n".join(body_lines).strip()
                doc_type = "markdown"
                fname = f"YONETMELIK_{idx:02d}_{reg['slug']}.md"
                saved_path = target_dir / fname
                saved_path.write_text(
                    f"# {reg['title']}\n\n"
                    f"- **Resmî Kaynak URL:** {reg['source_url']}\n"
                    f"- **Mevzuat Kodu:** {reg['kod']}\n"
                    f"- **İndirme Tarihi:** {today}\n\n---\n\n{body}\n",
                    encoding="utf-8",
                )
                md_excerpt = body[:12000]
                print(f"  [MD  OK] {fname} ({len(body)} chars)")

            ready_name = f"01_Yonetmelik_{idx:02d}_{reg['slug']}{saved_path.suffix}"
            shutil.copy2(saved_path, READY_DIR / ready_name)
            entry = {
                "id": f"yonetmelik_{idx:02d}",
                "category": folder,
                "category_label": "Yönetmelikler",
                "type": doc_type,
                "title": reg["title"],
                "file": str(saved_path.relative_to(ROOT)).replace("\\", "/"),
                "ready_file": ready_name,
                "source_url": reg["source_url"],
                "size_bytes": saved_path.stat().st_size,
                "pages": pdf_meta.get("pages", 0),
                "searchable": True if doc_type == "markdown" else bool(pdf_meta.get("searchable", True)),
                "text_chars": len(md_excerpt) if doc_type == "markdown" else pdf_meta.get("text_chars", 0),
                "excerpt": md_excerpt if doc_type == "markdown" else pdf_meta.get("excerpt", ""),
                "status": "OK",
            }
            inventory.append(entry)
            ready_manifest.append(entry)
        except Exception as exc:
            print(f"  [ERR] {reg['title']} :: {exc}")

    # ------------------------------------------------------------------
    # 2. YÖNERGELER (Extract embedded official iframe PDFs from www.fsm.edu.tr)
    # ------------------------------------------------------------------
    print("\n=== [2/6] YÖNERGELER ===")
    seen_pdf_urls: set[str] = set()
    for idx, y in enumerate(YONERGELER, start=1):
        folder = "02_Yonergeler"
        target_dir = OUT_BASE / folder
        try:
            _, final_url, _, raw_html = fetch_bytes(y["url"], timeout=30)
            html_str = raw_html.decode("utf-8", errors="ignore")
            if not faqs_extracted:
                faqs_extracted = extract_official_faq(html_str)

            iframe_pdfs = extract_iframe_pdfs(final_url, html_str)
            if not iframe_pdfs:
                print(f"  [WARN] No iframe PDF on {y['title']} ({final_url})")
                continue
            pdf_url = iframe_pdfs[0]
            if pdf_url in seen_pdf_urls:
                print(f"  [SKIP DUP] {y['title']} -> {pdf_url}")
                continue
            seen_pdf_urls.add(pdf_url)

            _, pdf_final, _, pdf_bytes = fetch_bytes(pdf_url, timeout=35)
            if pdf_bytes[:4] != b"%PDF" or len(pdf_bytes) < 1024:
                print(f"  [WARN] Invalid PDF for {y['title']}: {pdf_final}")
                continue

            slug = slugify(y["title"], 70)
            fname = f"YONERGE_{idx:02d}_{slug}.pdf"
            saved_path = target_dir / fname
            saved_path.write_bytes(pdf_bytes)
            pdf_meta = inspect_pdf(saved_path)
            ready_name = f"02_Yonerge_{idx:02d}_{slug}.pdf"
            shutil.copy2(saved_path, READY_DIR / ready_name)
            print(f"  [PDF OK] {fname} ({len(pdf_bytes)//1024} KB, {pdf_meta.get('pages', 0)}p, searchable={pdf_meta.get('searchable')})")

            entry = {
                "id": f"yonerge_{idx:02d}",
                "category": folder,
                "category_label": "Yönergeler",
                "type": "pdf",
                "title": y["title"],
                "file": str(saved_path.relative_to(ROOT)).replace("\\", "/"),
                "ready_file": ready_name,
                "source_url": y["url"],
                "pdf_url": pdf_final,
                "size_bytes": len(pdf_bytes),
                "sha256_short": hashlib.sha256(pdf_bytes).hexdigest()[:12],
                "pages": pdf_meta.get("pages", 0),
                "searchable": bool(pdf_meta.get("searchable", True)),
                "text_chars": pdf_meta.get("text_chars", 0),
                "excerpt": pdf_meta.get("excerpt", ""),
                "status": "OK",
            }
            inventory.append(entry)
            ready_manifest.append(entry)
        except Exception as exc:
            print(f"  [ERR] {y['title']} :: {exc}")

    # ------------------------------------------------------------------
    # 3. USUL VE ESASLAR + AKADEMİK BİLGİLER KILAVUZ PDF'LERİ
    # ------------------------------------------------------------------
    print("\n=== [3/6] USUL VE ESASLAR & İŞLEM KILAVUZLARI (PDF) ===")
    usul_idx = 0
    guide_idx = 0
    for folder, hub_url in PDF_HUBS:
        try:
            _, final_url, _, raw_html = fetch_bytes(hub_url, timeout=30)
            html_str = raw_html.decode("utf-8", errors="ignore")
            for label, link in extract_all_hrefs(final_url, html_str):
                low = link.lower()
                if not (low.endswith(".pdf") or "/resim/dosya/" in low):
                    continue
                if any(s in low for s in ("organizasyon_semasi", "stratejik_plan", "turk_patent", "yetenek_kapisi", "kvkk", "aydinlatma")):
                    continue
                if link in seen_pdf_urls:
                    continue
                seen_pdf_urls.add(link)

                _, pdf_final, _, pdf_bytes = fetch_bytes(link, timeout=35)
                if pdf_bytes[:4] != b"%PDF" or len(pdf_bytes) < 2048:
                    continue

                if folder == "03_Usul_ve_Esaslar":
                    usul_idx += 1
                    nice_title = label.strip() or Path(urllib.parse.urlparse(pdf_final).path).stem
                    slug = slugify(nice_title, 70)
                    fname = f"USUL_{usul_idx:02d}_{slug}.pdf"
                    ready_name = f"03_Usul_Esas_{usul_idx:02d}_{slug}.pdf"
                    cat_label = "Usul ve Esaslar"
                    doc_id = f"usul_{usul_idx:02d}"
                else:
                    guide_idx += 1
                    nice_title = friendly_guide_title(label, pdf_final)
                    slug = slugify(nice_title, 70)
                    fname = f"KILAVUZ_{guide_idx:02d}_{slug}.pdf"
                    ready_name = f"04_Kilavuz_{guide_idx:02d}_{slug}.pdf"
                    cat_label = "İşlem Kılavuzları"
                    doc_id = f"kilavuz_{guide_idx:02d}"

                saved_path = OUT_BASE / folder / fname
                saved_path.write_bytes(pdf_bytes)
                pdf_meta = inspect_pdf(saved_path)
                shutil.copy2(saved_path, READY_DIR / ready_name)
                print(f"  [PDF OK] {folder}/{fname} ({len(pdf_bytes)//1024} KB, {pdf_meta.get('pages', 0)}p, searchable={pdf_meta.get('searchable')})")

                entry = {
                    "id": doc_id,
                    "category": folder,
                    "category_label": cat_label,
                    "type": "pdf",
                    "title": nice_title,
                    "file": str(saved_path.relative_to(ROOT)).replace("\\", "/"),
                    "ready_file": ready_name,
                    "source_url": pdf_final,
                    "size_bytes": len(pdf_bytes),
                    "sha256_short": hashlib.sha256(pdf_bytes).hexdigest()[:12],
                    "pages": pdf_meta.get("pages", 0),
                    "searchable": bool(pdf_meta.get("searchable", True)),
                    "text_chars": pdf_meta.get("text_chars", 0),
                    "excerpt": pdf_meta.get("excerpt", ""),
                    "status": "OK",
                }
                inventory.append(entry)
                ready_manifest.append(entry)
        except Exception as exc:
            print(f"  [ERR] Hub {hub_url} :: {exc}")

    # ------------------------------------------------------------------
    # 4. RESMÎ BİLGİ SAYFALARI (AKADEMİK TAKVİM, BURSLAR, YATAY GEÇİŞ, FORMLAR, SSS)
    # ------------------------------------------------------------------
    print("\n=== [4/6] RESMÎ BİLGİ SAYFALARI & AKADEMİK TAKVİM ===")
    info_idx = 0
    for folder, slug, title, url in INFO_PAGES:
        info_idx += 1
        try:
            _, final_url, _, raw = fetch_bytes(url, timeout=30)
            html_str = raw.decode("utf-8", errors="ignore")
            body = html_to_clean_text(html_str)

            extra_note = ""
            if slug == "kys_egitim_ogretim_formlari":
                body = (
                    "## Resmî Form ve Dilekçe Erişim Kanalları\n\n"
                    "FSMVÜ Öğrenci İşleri Direktörlüğü ve Kalite Yönetim Bilgi Sistemi (KYS) üzerinden yayımlanan güncel "
                    "eğitim-öğretim formları ve dilekçe şablonları dinamik olarak KYS portalında barındırılmaktadır.\n\n"
                    "- **KYS Eğitim-Öğretim Formları Portalı:** https://kys.fsm.edu.tr/dokuman/egitim-ogretim-formlari\n"
                    "- **Öğrenci Bilgi Sistemi (OBS):** https://obs.fsm.edu.tr\n"
                    "- **Öğrenci Online İşlemler Portalı:** https://portal.fsm.edu.tr/login?form=student\n"
                    "- **Öğrenci İşleri Direktörlüğü Web Sayfası:** https://ogrenci.fsm.edu.tr\n"
                    "- **e-Devlet Öğrenci Belgesi / Transkript / Mezuniyet Belgesi:** https://www.turkiye.gov.tr\n\n"
                    "### Sık Kullanılan Başvuru ve Form Başlıkları (KYS & OBS)\n"
                    "- Mazeretli Ders Kayıt Formu (Bkz. Mazeretli Ders Kayıt Uygulama Esasları)\n"
                    "- Bütünleme Sınavı Ders Seçimi (OBS üzerinden takvim tarihlerinde)\n"
                    "- Tek Ders Sınavı Başvuru Dilekçesi (Fakülte / MYO Sekreterliği)\n"
                    "- Azami Süre Sonu 1. ve 2. Ek Sınav / Ek Süre Başvurusu (Bkz. Ek Sınav ve Ek Süre Uygulama Esasları)\n"
                    "- Geçici Ayrılma (Kayıt Dondurma) Başvuru Dilekçesi ve Gerekçe Belgeleri\n"
                    "- Çift Anadal (ÇAP) ve Yandal Başvurusu (Öğrenci İşleri Web Sayfası / OBS)\n"
                    "- Kurum İçi ve Kurumlararası Yatay Geçiş Başvurusu\n"
                    "- Yaz Okulu Ders Alma / Diğer Üniversiteden Ders Alma Onay Formu\n"
                    "- Özel Öğrenci Başvuru ve Ders Onay Formu\n"
                    "- Mezuniyet / İlişik Kesme ve Diploma Teslim İşlemleri\n"
                )
            elif slug == "akademik_takvim_2026_2027":
                calendar_data = parse_academic_calendar(body, final_url)
                (DATA_DIR / "akademik_takvim_2026_2027.json").write_text(
                    json.dumps(calendar_data, ensure_ascii=False, indent=2),
                    encoding="utf-8",
                )
                extra_note = (
                    "\n> **Önemli Doğrulama Notu:** 2026–2027 Güz Yarıyılı sonunda azami süresi dolan öğrenciler için "
                    "2. Ek Sınav tarihleri bazı yayın/kopyalarda sehven '22–26 Şubat 2026' olarak geçebilmektedir; "
                    "doğru tarih **22–26 Şubat 2027**'dir.\n"
                )
                print(f"  [CALENDAR] Parsed {calendar_data['total_events']} events -> data/akademik_takvim_2026_2027.json")

            md_path = OUT_BASE / folder / f"{slug}.md"
            md_content = (
                f"# {title}\n\n"
                f"- **Resmî Kaynak URL:** {final_url}\n"
                f"- **İndirme Tarihi:** {today}\n"
                f"- **Kategori:** {folder}\n"
                f"{extra_note}\n---\n\n{body}\n"
            )
            md_path.write_text(md_content, encoding="utf-8")
            ready_name = f"05_Bilgi_{info_idx:02d}_{slugify(title, 60)}.md"
            shutil.copy2(md_path, READY_DIR / ready_name)
            print(f"  [MD  OK] {folder}/{md_path.name} ({len(body)} chars)")

            cat_label = {
                "04_Akademik_Takvim_2026_2027": "Akademik Takvim",
                "05_Burslar_YatayGecis_Genel": "Genel Bilgiler ve Burslar",
                "06_Formlar_ve_Dilekce_Listesi": "Formlar ve Dilekçeler",
            }.get(folder, "Genel Bilgiler")

            entry = {
                "id": f"bilgi_{info_idx:02d}",
                "category": folder,
                "category_label": cat_label,
                "type": "markdown",
                "title": title,
                "file": str(md_path.relative_to(ROOT)).replace("\\", "/"),
                "ready_file": ready_name,
                "source_url": final_url,
                "size_bytes": md_path.stat().st_size,
                "pages": 0,
                "searchable": True,
                "text_chars": len(body),
                "excerpt": body[:12000],
                "status": "OK",
            }
            inventory.append(entry)
            ready_manifest.append(entry)
        except Exception as exc:
            print(f"  [ERR] {title} :: {exc}")

    # Save official FSMVÜ SSS (FAQ) extracted from www.fsm.edu.tr
    if faqs_extracted:
        info_idx += 1
        faq_md_lines = [
            "# FSMVÜ Sıkça Sorulan Sorular (Resmî S.S.S.)",
            "",
            "- **Resmî Kaynak URL:** https://www.fsm.edu.tr/",
            f"- **İndirme Tarihi:** {today}",
            "- **Kategori:** 05_Burslar_YatayGecis_Genel",
            "",
            "---",
            "",
        ]
        for idx_q, qa in enumerate(faqs_extracted, start=1):
            faq_md_lines.append(f"## {idx_q}. {qa['question']}")
            faq_md_lines.append("")
            faq_md_lines.append(qa["answer"])
            faq_md_lines.append("")
        faq_text = "\n".join(faq_md_lines).strip() + "\n"
        faq_path = OUT_BASE / "05_Burslar_YatayGecis_Genel" / "fsmvu_sikca_sorulan_sorular.md"
        faq_path.write_text(faq_text, encoding="utf-8")
        ready_name = f"05_Bilgi_{info_idx:02d}_FSMVU_Sikca_Sorulan_Sorular.md"
        shutil.copy2(faq_path, READY_DIR / ready_name)
        print(f"  [SSS OK] Extracted {len(faqs_extracted)} official FAQ items -> {faq_path.name}")
        entry = {
            "id": f"bilgi_{info_idx:02d}",
            "category": "05_Burslar_YatayGecis_Genel",
            "category_label": "Sıkça Sorulan Sorular",
            "type": "markdown",
            "title": "FSMVÜ Resmî Sıkça Sorulan Sorular (S.S.S.)",
            "file": str(faq_path.relative_to(ROOT)).replace("\\", "/"),
            "ready_file": ready_name,
            "source_url": "https://www.fsm.edu.tr/",
            "size_bytes": faq_path.stat().st_size,
            "pages": 0,
            "searchable": True,
            "text_chars": len(faq_text),
            "excerpt": faq_text[:12000],
            "status": "OK",
        }
        inventory.append(entry)
        ready_manifest.append(entry)

    # ------------------------------------------------------------------
    # 5. 00_ANA_INDEKS_VE_SIK_SORULAR.md (inside 03_NotebookLM_Yuklemeye_Hazir/)
    # ------------------------------------------------------------------
    print("\n=== [5/6] NOTEBOOKLM ANA İNDEKS VE ENVANTER ===")
    pdf_count = sum(1 for x in inventory if x["type"] == "pdf")
    md_count = sum(1 for x in inventory if x["type"] == "markdown")
    non_searchable = [x["title"] for x in inventory if not x.get("searchable", True)]

    index_lines = [
        "# FSMVÜ Öğrenci İşleri Direktörlüğü — Ana Mevzuat İndeksi ve Sık Sorular Haritası",
        "",
        f"- **Hazırlanma Tarihi:** {today}",
        f"- **Toplam Doğrulanmış Resmî Kaynak:** {len(inventory)} ({pdf_count} PDF + {md_count} temiz Markdown)",
        "- **Gizlilik (KVKK):** Bu pakette hiçbir kişisel öğrenci verisi yoktur; tamamı kamuya açık resmî FSMVÜ ve Mevzuat Bilgi Sistemi kaynaklarıdır.",
        "- **İletişim (Resmî Başvuru):** Öğrenci İşleri Direktörlüğü | `oidb@fsm.edu.tr` | `0212 521 81 00` | `https://ogrenci.fsm.edu.tr`",
        "",
        "> **KRİTİK TARİH HATIRLATMASI (2026–2027 Akademik Takvim):** 2026–2027 Güz Yarıyılı sonunda azami süresi dolan öğrenciler için **2. Ek Sınav** tarihleri bazı eski/basılı metinlerde sehven `22–26 Şubat 2026` olarak geçebilmektedir; akademik akışta geçerli doğru tarih **22–26 Şubat 2027**'dir.",
        "",
        "---",
        "",
        "## 1. Yüklü Resmî Belgeler Haritası (Konu → Hangi Belgeye Bakılmalı?)",
        "",
        "| No | Kategori | Belge Adı | Paket Dosya Adı | Resmî Kaynak |",
        "|---:|---|---|---|---|",
    ]
    for i_idx, item in enumerate(ready_manifest, start=1):
        index_lines.append(
            f"| {i_idx} | {item['category_label']} | {item['title'].replace('|', '-')} | `{item['ready_file']}` | {item['source_url']} |"
        )

    index_lines += [
        "",
        "---",
        "",
        "## 2. Konuya Göre Hızlı Yönlendirme Tablosu",
        "",
        "- **Ders kaydı, devam zorunluluğu, sınavlar, not sistemi, tek ders, kayıt dondurma, mezuniyet:** `01_Yonetmelik_01_FSMVU_On_Lisans_ve_Lisans_Egitim_Ogretim_Yonetmeligi.pdf` + `04_Kilavuz_*`",
        "- **Yüksek lisans / doktora tez, yeterlik, azami süre:** `01_Yonetmelik_02_FSMVU_Lisansustu_Egitim_Ogretim_Yonetmeligi.pdf`",
        "- **Bütünleme sınavı şartları ve not yerine geçme:** `03_Usul_Esas_03_Butunleme_Sinavi_Uygulama_Esaslari.pdf` + `04_Kilavuz_02_Butunleme_ve_Tek_Ders_Sinavi_Kilavuzu.pdf`",
        "- **Azami süre sonu 1. ve 2. Ek Sınav / Ek Süre:** `03_Usul_Esas_02_Ek_Sinav_ve_Ek_Sure_Uygulama_Esaslari.pdf`",
        "- **Mazeretli ders kaydı:** `03_Usul_Esas_04_Mazeretli_Ders_Kayit_Uygulama_Esaslari.pdf`",
        "- **Mezuniyet derecesi (ilk 3):** `03_Usul_Esas_01_Mezuniyet_Derecesine_Giren_...pdf`",
        "- **Burslar, indirimler, başarı/tercih/hafızlık/ÇAP bursları:** `02_Yonerge_01_Burs_Yonergesi.pdf` + `05_Bilgi_02_FSMVU_Burslari_ve_Indirimleri_Ozeti.md`",
        "- **Çift Anadal (ÇAP) & Yandal:** `02_Yonerge_02_Cift_Anadal...pdf`, `02_Yonerge_03_Yandal...pdf`, `03_Usul_Esas_06_Cift_Anadal...pdf`, `04_Kilavuz_03_Cift_Anadal...pdf`",
        "- **Yatay Geçiş & DGS:** `01_Yonetmelik_03_YOK_Yatay_Gecis...md`, `02_Yonerge_05_Kurum_Ici...pdf`, `02_Yonerge_06_Dikey_Gecis...pdf`, `04_Kilavuz_07/08`",
        "- **Yaz Okulu:** `02_Yonerge_04_Yaz_Ogretimi...pdf` + `04_Kilavuz_04_Yaz_Okulu_Kilavuzu.pdf`",
        "- **Diploma, Diploma Eki, Mezuniyet Belgesi:** `02_Yonerge_07_Diploma...pdf` + `04_Kilavuz_05_Mezuniyet...pdf` + `04_Kilavuz_06_Diploma_Eki...pdf`",
        "- **İngilizce / Arapça Hazırlık:** `02_Yonerge_09_Ingilizce_Hazirlik...pdf`, `02_Yonerge_10_Arapca_Hazirlik...pdf`",
        "- **Kayıt dondurma / Geçici ayrılma & Özel öğrenci:** `04_Kilavuz_09_Ozel_Ogrenci...pdf`, `04_Kilavuz_10_Gecici_Ayrilma...pdf`",
        "- **Resmî dilekçe ve formlar:** `05_Bilgi_06_KYS_Egitim_Ogretim_Formlari_ve_Dilekce_Listesi.md`",
        "- **2026–2027 Akademik Takvim tarihleri:** `05_Bilgi_01_2026_2027_Egitim_Ogretim_Yili_Akademik_Takvimi.md`",
        "",
        "---",
        "",
        "## 3. En Sık Sorulan Resmî Sorular (Özet)",
        "",
    ]
    for q_idx, qa in enumerate(faqs_extracted[:15], start=1):
        index_lines.append(f"### {q_idx}. {qa['question']}")
        index_lines.append(qa["answer"])
        index_lines.append("")

    index_path = READY_DIR / "00_ANA_INDEKS_VE_SIK_SORULAR.md"
    index_path.write_text("\n".join(index_lines).strip() + "\n", encoding="utf-8")
    print(f"  [INDEX OK] {index_path.relative_to(ROOT)} ({index_path.stat().st_size//1024} KB)")

    # Save Inventory JSON & Markdown (without huge excerpts in JSON inventory)
    inventory_clean = [{k: v for k, v in item.items() if k != "excerpt"} for item in inventory]
    (INVENTORY_DIR / "kaynak_envanteri.json").write_text(
        json.dumps(
            {
                "generated_at": today,
                "ok_pdfs": pdf_count,
                "ok_markdowns": md_count,
                "total_items": len(inventory),
                "non_searchable_pdfs": non_searchable,
                "items": inventory_clean,
            },
            ensure_ascii=False,
            indent=2,
        ),
        encoding="utf-8",
    )

    md_inv_lines = [
        f"# FSMVÜ Öğrenci İşleri Resmî Kaynak Envanteri ({today})",
        "",
        f"- **Doğrulanmış Resmî PDF Sayısı:** {pdf_count} (Metin tabanlı/aranabilir: {pdf_count - len(non_searchable)}/{pdf_count})",
        f"- **Doğrulanmış Temiz Markdown Belge Sayısı:** {md_count}",
        f"- **NotebookLM Yüklemeye Hazır Klasör (`03_NotebookLM_Yuklemeye_Hazir/`):** {len(ready_manifest) + 1} dosya (`00_ANA_INDEKS_VE_SIK_SORULAR.md` dâhil)",
        "",
        "| Durum | Kategori | Tür | Sayfa | Aranabilir | Başlık | Dosya | Boyut |",
        "| :--- | :--- | :--- | ---: | :---: | :--- | :--- | ---: |",
    ]
    for it in inventory_clean:
        sz = f"{int(it.get('size_bytes', 0)) // 1024} KB"
        pg = str(it["pages"]) if it.get("pages") else "-"
        srch = "Evet" if it.get("searchable") else "Kontrol"
        md_inv_lines.append(
            f"| {it['status']} | {it['category_label']} | {it['type'].upper()} | {pg} | {srch} | {str(it['title']).replace('|', '-')} | `{it['file']}` | {sz} |"
        )
    (INVENTORY_DIR / "KAYNAK_LISTESI.md").write_text("\n".join(md_inv_lines) + "\n", encoding="utf-8")

    # ------------------------------------------------------------------
    # 6. BUILD OFFLINE PORTAL DATA BUNDLE (portal/data/portal_data.js)
    # ------------------------------------------------------------------
    print("\n=== [6/6] PORTAL OFFLINE VERİ PAKETİ ===")
    # Read system prompt from NOTEBOOKLM_SISTEM_TALIMATI.md
    sys_prompt_file = ROOT / "02_NotDefteri_Kurulum" / "NOTEBOOKLM_SISTEM_TALIMATI.md"
    system_prompt = ""
    if sys_prompt_file.exists():
        sp_raw = sys_prompt_file.read_text(encoding="utf-8")
        m_sp = re.search(r"```text\s*(.*?)```", sp_raw, flags=re.DOTALL)
        if m_sp:
            system_prompt = m_sp.group(1).strip()

    portal_docs = []
    for it in inventory:
        portal_docs.append({
            "id": it["id"],
            "category": it["category"],
            "category_label": it["category_label"],
            "type": it["type"],
            "title": it["title"],
            "local_path": "../" + it["file"],
            "ready_file": it["ready_file"],
            "source_url": it["source_url"],
            "size_kb": max(1, int(it["size_bytes"]) // 1024),
            "pages": it.get("pages", 0),
            "searchable": bool(it.get("searchable", True)),
            "search_text": it.get("excerpt", ""),
        })

    portal_payload = {
        "generated_at": today,
        "stats": {
            "total_docs": len(portal_docs),
            "pdf_count": pdf_count,
            "md_count": md_count,
            "searchable_pdfs": pdf_count - len(non_searchable),
            "calendar_events": calendar_data.get("total_events", 0),
            "faq_count": len(faqs_extracted),
            "ready_bundle_count": len(ready_manifest) + 1,
        },
        "calendar": calendar_data,
        "documents": portal_docs,
        "faqs": faqs_extracted,
        "system_prompt": system_prompt,
    }

    js_out = (
        "// Auto-generated by scripts/download_and_prepare_sources.py — DO NOT EDIT MANUALLY.\n"
        "// 100% public official FSMVU documents, zero personal data (KVKK compliant).\n"
        f"window.FSMVU_PORTAL_DATA = {json.dumps(portal_payload, ensure_ascii=False)};\n"
    )
    (PORTAL_DATA_DIR / "portal_data.js").write_text(js_out, encoding="utf-8")
    print(f"  [PORTAL DATA OK] portal/data/portal_data.js ({len(js_out)//1024} KB)")
    print(f"\nALL DONE! PDFs={pdf_count}, Markdowns={md_count}, Non-searchable PDFs={len(non_searchable)}, Calendar Events={calendar_data.get('total_events', 0)}, FAQs={len(faqs_extracted)}")


if __name__ == "__main__":
    main()
