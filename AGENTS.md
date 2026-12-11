# AGENTS.md — FSMVÜ Mevzuat ve Prosedür Not Defteri Projesi

## Proje Kimliği
- **Proje:** FSMVÜ Öğrenci İşleri Direktörlüğü — Mevzuat, Prosedür ve Akademik Takvim Bilgi Merkezi (0 TL Ek Masraflı: Gemini Not Defteri [NotebookLM] Hazır Paketi + Modern Lokal/Statik Web Portalı).
- **Hedef Kullanıcılar:** 1. Faz: Öğrenci İşleri Direktörlüğü personeli; 2. Faz: FSMVÜ öğrencileri (kamuya açık salt okunur paylaşım).

## Kırmızı Çizgiler (KVKK & Maliyet)
1. **SIFIR KİŞİSEL VERİ (KVKK):** Bu projede yalnızca **kamuya açık resmî FSMVÜ mevzuatı, yönergeleri, usul-esasları, akademik takvimi ve kılavuzları** kullanılır. Asla gerçek öğrenci adı, T.C. Kimlik No, öğrenci numarası, not dökümü veya özel belge eklenmez.
2. **SIFIR EK MALİYET (0 TL):** Ücretli API, harici bulut veritabanı veya ücretli sunucu gereksinimi eklenmez. Yapay zekâ soru-cevap katmanı **Gemini Not Defteri (eski NotebookLM)** bağlantısıyla çalışır; yerel/statik web arayüzü tamamen çevrimdışı (offline) veya ücretsiz statik hosting üzerinde çalışır.
3. **DOĞRULANMIŞ KAYNAK:** Halüsinasyon/uydurma tarih veya madde eklenmez. Tüm tarih ve mevzuat bilgileri `01_NotDefteri_Kaynaklari/` altındaki indirilmiş resmî FSMVÜ dosyalarından ve resmî kaynak URL'lerinden okunur. (Bilinen canlı hata notu: 2026–2027 Akademik Takviminde 2. Ek Sınav tarihi sitede sehven "22–26 Şubat 2026" yazmaktadır; arayüzde/notlarda 2027 olarak uyarılı gösterilmelidir.)

## Tasarım Kuralları
- `tasarim/DESIGN_TOKENS_OZET.md` (ve varsa kullanıcının yüklediği `fsmvu_design_report.json`) içindeki **FSMVÜ yeni web sitesi kurumsal kimliğine** (`#006580`, `#004E63`, `#02141C`, `#F5333F`, `#FCD17D`, `#2F9E44`, `Plus Jakarta Sans` + `Inter`) birebir uyulur.
- Arayüz dili **sade, modern, gündelik Türkçe**dir; teknik jargon içermez. Çalışma arkadaşları ve öğrenciler tarafından 10 saniyede anlaşılır olmalıdır.
- Masaüstü ve mobil ekranlarda tam duyarlı (responsive) olmalı, tarayıcıda görsel doğrulaması yapılmalıdır.

## Kod ve Kalite Standartları
- Kod yorumları ve teknik dosyalar İngilizce, kullanıcı arayüzü ve dokümantasyon sade Türkçe olmalıdır.
- Python betikleri Python 3.10+ tip belirteçli, `pathlib` kullanan ve UTF-8 güvenli olmalıdır.
- Değişiklik sonrası uygulama gerçek tarayıcıda açılıp görsel ve işlevsel olarak doğrulanmalıdır.
