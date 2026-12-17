# FSMVÜ Öğrenci İşleri Direktörlüğü — 7/24 Bulut Arka Ucu ve Ortak Drive Kurulum Rehberi (0 TL)

**Geliştirme:** Mahmut GÖK — Öğrenci İşleri Büro Görevlisi (Dijitalleştirme ve Teknoloji Süreçleri)

Bu klasördeki betikler, **hiçbir bilgisayar açık olmasa bile** Google'ın sunucularında `@fsm.edu.tr` kurumsal veri koruması altında 7/24 çalışır:
- Her 15 dakikada bir `ogrenci.fsm.edu.tr`, `fsm.edu.tr`, `yok.gov.tr/tr/announcements` ve `resmigazete.gov.tr` duyurularını **Yükseköğretim Beyaz Listesi** ile tarar; Ortak Drive'daki `02_Sistem_JSON/guncel_duyurular.json` dosyasını aynı `fileId` üzerinde (detay özeti ve PDF bağlantılarıyla) günceller.
- Her sabah `08:30`'da 2026-2027 Akademik Takvimindeki Öğrenci İşleri Direktörlüğü iç işlem tarihlerine 3 ve 1 iş günü kala hem Gmail Taslaklar kutusuna hazır EBYS üst yazı hatırlatması bırakır hem de tüm 10 personelin görebilmesi için `02_Sistem_JSON/aktif_takvim_uyarilari.json` dosyasını günceller.
- Masaüstü uygulaması 10 personel canlı e-posta kilidini doğrudan `@fsm.edu.tr` OAuth ile **Google Sheets API v4** (`03_Eposta_Kilit_Tablosu`) üzerinden okur/yazar; günlük temizlik betiği 7 günden eski kilit satırlarını otomatik temizler.

## 5 Dakikada Kurulum Adımları (`mgok@fsm.edu.tr`)

1. `mgok@fsm.edu.tr` hesabıyla [script.google.com](https://script.google.com/) adresine girin → **Yeni Proje** açın ve adını `FSMVU_OgrenciIsleri_7x24_ArkaUc` yapın.
2. Sol menüdeki **Proje Ayarları (⚙️)** ekranında **`"appsscript.json" manifest dosyasını düzenleyicide göster`** kutusunu işaretleyin.
3. Bu klasördeki 6 dosyayı aynı adlarla Apps Script düzenleyicisine yapıştırın: `appsscript.json`, `Config.gs`, `Scraper.gs`, `CalendarAlerts.gs`, `MailLockService.gs`, `Code.gs`.
4. Üst araç çubuğundan `setupTriggers` fonksiyonunu seçip **Çalıştır** düğmesine basın ve `@fsm.edu.tr` izin onayını verin.
5. Ortak Drive'daki **`02_Sistem_JSON`** klasörüne şu 3 hazır dosyayı yükleyin:
   - `team-config.json` (`02_Sistem_JSON_Sablonlari/team-config.template.json` şablonundan doldurup; 10 personel için dilerseniz `gemini_api_keys` dizisine ek ücretsiz anahtar ekleyebilirsiniz)
   - `takvim_2026_2027.json` (`02_Sistem_JSON_Sablonlari/takvim_2026_2027.json`)
   - `verified_faq_cache.json` (`02_Sistem_JSON_Sablonlari/verified_faq_cache.json`)
6. Google Cloud Console (`OAuth consent screen -> Scopes` ve `Library`) ekranında **Google Sheets API**'yi etkinleştirin ve kapsamlara `https://www.googleapis.com/auth/spreadsheets` ekleyin (10 personel canlı e-posta kilidi için).

> **Güvenlik Notu:** `team-config.json` yalnızca `@fsm.edu.tr` Ortak Drive içinde kalmalıdır; asla GitHub deposuna yüklenmez.
