# FSMVÜ Yeni Web Sitesi Tasarım Sistemi Özeti (`test.fatihsultan.edu.tr/tr/ogrenci-isleri-direktorlugu`)

Bu dosya, kullanıcı tarafından yüklenen BEKAssets tasarım raporundan çıkarılan **resmî FSMVÜ Öğrenci İşleri Direktörlüğü tasarım tokenlarıdır**. Geliştirilecek tüm arayüzler bu kimliğe %100 sadık kalmalıdır.

## Renk Paleti
- **Ana Kurumsal Teal (`--fsm-teal` / `--color-primary`):** `#006580`
- **Ana Teal Hover / Koyu (`--fsm-teal-dk` / `--color-teal-600`):** `#004E63` / `#004D61` / `#003D4D`
- **Açık Teal Zemin (`--fsm-teal-lt` / `--teal-light`):** `#E6F2F6` / `#E8F4F7`
- **Koyu Lacivert / Mürekkep (`--fsm-navy` / `--color-ink`):** `#02141C`
- **Gövde Metni (`--color-text`):** `#1E293B`
- **İkincil / Soluk Metin (`--color-muted`):** `#64748B` / `#45556C` / `#9AABB5`
- **Kurumsal Kırmızı Vurgu (`--fsm-red` / `--color-accent`):** `#F5333F` (Hover: `#D42B35`, Yumuşak zemin: `#FEF2F2`)
- **Kurumsal Altın Vurgu (`--fsm-gold` / `--color-highlight`):** `#FCD17D` (Koyu: `#E8A920`, Açık zemin: `#FFF6E3`)
- **Başarı / Onay Yeşili (`--eco` / `--accent`):** `#2F9E44` / `#009767` (Açık zemin: `#ECFDF5`)
- **Sayfa Zeminleri:** `#FFFFFF` (kartlar), `#F4F7FA` / `#F8FAFC` (ana arka plan), `#F6F3EE` (`--kagit` sıcak editorial vurgu)
- **Hero / Ofis Koyu Zemin Gradyanı (`--ofis-zemin`):** `radial-gradient(90% 120% at 85% 10%, #0e7792 0%, #08586d 45%, #053e4e 85%)`

## Tipografi
- **Başlık Fontu (`--font-display`):** `Plus Jakarta Sans` (Ağırlıklar: `300`, `700`, `800`)
  - Hero `h1`: `38px`, weight `800`, line-height `47.5px`, letter-spacing `-0.6px`, `#FFFFFF`
  - Bölüm `h2`: `36px–42px`, weight `800` (veya ince `300` + kalın `800` ikili kontrast!), uppercase, letter-spacing `-1.5px`, `#006580` / `#9AABB5`
- **Gövde Fontu (`--font-body`):** `Inter` (Ağırlıklar: `400`, `600`, `700`, `800`)
  - Kart başlıkları `h3`: `18px`, weight `700`, `#02141C`
  - Metin: `14px–16px`, line-height `1.5–1.625`, `#1E293B`

## Köşe Yuvarlaklıkları, Gölgeler ve Düzen
- **Border Radius:** Kartlar `16px–24px`, butonlar/rozetler `12px–14px`, pill rozetler `9999px`
- **Gölgeler:**
  - Kart: `0 10px 30px rgba(0, 0, 0, 0.04)`
  - Vurgulu Teal Hover: `0 16px 40px rgba(0, 101, 128, 0.15)`
  - Kırmızı CTA Vurgu: `0 4px 14px rgba(245, 51, 63, 0.35)`
- **Konteyner Genişliği:** `max-width: 1440px`, ferah kart boşlukları (`gap: 24px–26px`), modern glassmorphism üst başlıklar (`rgba(255,255,255,0.06)` + ince kenarlık).
