# AGENTS.md — FSMVÜ Öğrenci İşleri Mevzuat ve Prosedür Asistanı Projesi

## Proje Kimliği
- **Proje:** Fatih Sultan Mehmet Vakıf Üniversitesi (FSMVÜ) Öğrenci İşleri Direktörlüğü — **0 TL ek masraflı, KVKK korumalı, dijital imzalı (`Ed25519 + SHA-256`) Windows 10/11 masaüstü uygulaması (`FSMVÜ Mevzuat Asistanı v1.0.0`)** + 7/24 `@fsm.edu.tr` Google Ortak Drive / Apps Script bulut arka ucu.
- **Hedef Kullanıcılar:** Öğrenci İşleri Direktörlüğü personeli (çoklu personel kilit ve Gmail Taslak entegrasyonu).
- **Kurumsal Künye:** `Mahmut GÖK — Öğrenci İşleri Büro Görevlisi (Dijitalleştirme ve Teknoloji Süreçleri)`.

## Kırmızı Çizgiler (KVKK & Maliyet & Güvenlik)
1. **SIFIR KİŞİSEL VERİ (KVKK):** Repoda, paketlenmiş verilerde ve `localStorage` geçmişinde gerçek öğrenci adı, T.C. Kimlik No, öğrenci numarası, e-posta veya özel belge bulundurulmaz. Tüm bulut API çağrıları yerelde maskelenmiş metin üzerinden yapılır; görseller yalnızca Windows yerleşik çevrimdışı OCR (`Windows.Media.Ocr`) ile okunup maskelenir.
2. **SIFIR EK MALİYET (0 TL) & SIFIR YEREL AI MODELİ:** Ücretli API, harici bulut veritabanı veya yerel LLM/ONNX modeli kullanılmaz. Arka uç 7/24 `@fsm.edu.tr` Google Ortak Drive + Apps Script üzerinden çalışır.
3. **DOĞRULANMIŞ RESMÎ KAYNAK:** Tüm mevzuat ve 2026–2027 Akademik Takvim verileri `01_NotDefteri_Kaynaklari/` ve `data/akademik_takvim_2026_2027.json` (düzeltilmiş güncel takvim) içindeki doğrulanmış resmî FSMVÜ / YÖK / Resmî Gazete kaynaklarından üretilir.
4. **DOĞRUDAN E-POSTA GÖNDERİMİ YOK:** Uygulama dışarıya doğrudan e-posta göndermez; yanıtları yalnızca kurumsal HTML imzayla personelin `@fsm.edu.tr` Gmail Taslaklar klasörüne kaydeder.

## Tasarım ve Performans Kuralları
- **Tasarım Dili:** Yeni FSMVÜ web sitesi kurumsal kimliği (`#0B3540`, `#0F4C5C`, `#D92D3A`, `#C5A059`, yerel `Plus Jakarta Sans` + `Inter` fontları) × **iOS Liquid Glass** (açık ve koyu mod, %100 monokrom SVG ikonlar, 0 sistem emojisi, özel çerçevesiz pencere, dar kenar çubuğu).
- **Eski Windows 10/11 Performansı:** `backdrop-filter` en fazla 3 sabit katmanla sınırlı, düşük donanımda otomatik `lite` performans modu, tek parça bağımsız (`SelfContained`) ve WebView2'yi otomatik kuran Setup EXE.
- **Arayüz Dili:** Sade, modern, gündelik Türkçe; kod, yorum ve teknik betikler İngilizce.

## Kalite Kapıları
- Değişiklik sonrası `node --check`, DOM ID/CSS/Emoji denetimi, `dotnet build -c Release` (0 hata, 0 uyarı), `--self-test`, `scripts/secret-scan.ps1` ve gerçek tarayıcı görsel/performans doğrulaması çalıştırılır.
- **GitHub Yayın Kuralı:** Kullanıcı yerel kurulumu gözüyle kontrol edip açıkça "GitHub'a gönder" onayı vermeden `git commit`, `git push` veya `gh release upload` çalıştırılmaz.
