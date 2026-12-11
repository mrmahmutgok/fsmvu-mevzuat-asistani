"""Discover official public FSMVU Öğrenci İşleri regulations, directives, calendar, and FAQ links."""
from __future__ import annotations

import json
import re
import ssl
import urllib.parse
import urllib.request
from pathlib import Path

SEED_URLS = [
    "https://ogrenci.fsm.edu.tr/",
    "https://www.fsm.edu.tr/yonetmelikler",
    "https://www.fsm.edu.tr/yonergeler",
    "https://www.fsm.edu.tr/usul-ve-esaslar",
    "https://www.fsm.edu.tr/mevzuat",
    "https://test.fatihsultan.edu.tr/tr/ogrenci-isleri-direktorlugu",
]

KEYWORDS = (
    "yonetmelik",
    "yonerge",
    "esas",
    "takvim",
    "mevzuat",
    "sss",
    "sikca",
    "burs",
    "form",
    "dilekce",
    ".pdf",
    "mezuniyet",
    "yatay",
    "cap",
    "yandal",
    "yaz-okulu",
    "sinav",
    "ogrenci-isleri",
    "akademik",
    "muafiyet",
    "intibak",
    "diploma",
    "kayit",
)

HEADERS = {"User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) FSMVU-OIDB-Research/1.0"}


def fetch_html(url: str) -> tuple[int, str, str]:
    ctx = ssl.create_default_context()
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE
    req = urllib.request.Request(url, headers=HEADERS)
    with urllib.request.urlopen(req, context=ctx, timeout=20) as resp:
        raw = resp.read()
        html = raw.decode("utf-8", errors="ignore")
        return resp.status, resp.geturl(), html


def extract_links(base_url: str, html: str) -> list[dict[str, str]]:
    pattern = re.compile(r'<a\b[^>]*href=["\']([^"\']+)["\'][^>]*>(.*?)</a>', re.IGNORECASE | re.DOTALL)
    seen: set[str] = set()
    results: list[dict[str, str]] = []
    for href, label_html in pattern.findall(html):
        href = href.strip()
        if not href or href.startswith(("javascript:", "mailto:", "tel:", "#")):
            continue
        abs_url = urllib.parse.urljoin(base_url, href)
        label = re.sub(r"<[^>]+>", " ", label_html)
        label = re.sub(r"\s+", " ", label).strip()
        low = (abs_url + " " + label).lower()
        if any(k in low for k in KEYWORDS) and abs_url not in seen:
            seen.add(abs_url)
            results.append({"url": abs_url, "label": label[:180]})
    return results


def main() -> None:
    report: dict[str, object] = {}
    for url in SEED_URLS:
        try:
            status, final_url, html = fetch_html(url)
            links = extract_links(final_url, html)
            report[url] = {"status": status, "final_url": final_url, "count": len(links), "links": links}
            print(f"[OK] {url} -> {final_url} ({len(links)} relevant links)")
            for item in links[:25]:
                print(f"   - {item['label'] or '(no label)'} :: {item['url']}")
        except Exception as exc:
            report[url] = {"error": str(exc)}
            print(f"[ERR] {url} :: {exc}")

    out_path = Path(__file__).resolve().parent.parent / "00_envanter" / "kesif_linkleri.json"
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"\nSaved discovery report to: {out_path}")


if __name__ == "__main__":
    main()
