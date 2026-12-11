# Yeni Antigravity Sohbeti İçin Hazır Master Prompt

> **Nasıl Kullanılır?**
> 1. Google Antigravity'de **`C:\Users\Mahmut\Documents\FSMVU_Mevzuat_NotDefteri`** klasörünü proje (workspace) olarak aç.
> 2. Yeni bir sohbet başlat.
> 3. Aşağıdaki kutunun içindeki metni **olduğu gibi kopyalayıp yapıştır** (istersen elindeki `design-report.json` dosyasını da sohbete ekle, gerçi tüm tasarım tokenları zaten `tasarim/DESIGN_TOKENS_OZET.md` içinde hazır!).

---

```text
Merhaba! Bu proje klasörü Fatih Sultan Mehmet Vakıf Üniversitesi (FSMVÜ) Öğrenci İşleri Direktörlüğü için **0 TL ek masraflı** "Mevzuat ve Prosedür Not Defteri + Modern Web Bilgi Portalı" projesidir.

Önce klasördeki tüm dosyaları (`AGENTS.md`, `00_envanter/KAYNAK_LISTESI.md`, `01_NotDefteri_Kaynaklari/`, `02_NotDefteri_Kurulum/NOTEBOOKLM_SISTEM_TALIMATI.md`, `tasarim/DESIGN_TOKENS_OZET.md` ve `scripts/download_and_prepare_sources.py`) dikkatlice oku ve analiz et.

Senden adım adım, hiçbir şeyi yarım bırakmadan şu 5 işi uçtan uca tamamlamanı istiyorum:

### 1. Resmî Kaynakları Denetle, Eksikleri Tamamla ve NotebookLM İçin Mükemmelleştir
- `01_NotDefteri_Kaynaklari/` içindeki tüm indirilmiş PDF ve Markdown dosyalarını kontrol et (boş, bozuk, menü gürültülü veya eksik kalan FSMVÜ Yönetmelikleri / Yönergeleri / 2026-2027 Akademik Takvimi / Burslar / Yatay Geçiş / SSS varsa `ogrenci.fsm.edu.tr` ve `fsm.edu.tr` üzerinden eksiksiz tamamla).
- Tüm PDF'lerin metin tabanlı (aranabilir) olduğunu kontrol et; taranmış/resim PDF varsa raporla.
- `03_NotebookLM_Yuklemeye_Hazir/` adında tertemiz bir çıkış klasörü oluştur: Gemini Not Defteri'ne (NotebookLM) tek seferde sürükleyip bırakılacak şekilde tüm resmî belgeleri düzenli isimlendir (`01_Yonetmelik_...`, `02_Yonerge_...`, `03_UsulEsas_...`, `04_Takvim_2026_2027_...`, `05_Kilavuz_...`) ve hepsinin özet haritasını içeren `00_ANA_INDEKS_VE_SIK_SORULAR.md` dosyasını üret.
- 2026-2027 Akademik Takvimindeki tüm kritik tarihleri yapılandırılmış bir JSON dosyasına (`data/akademik_takvim_2026_2027.json`) ve temiz bir tabloya aktar (canlı sitedeki "22-26 Şubat 2026" yazım hatasını özellikle not düşerek uyarılı göster).

### 2. FSMVÜ Yeni Web Sitesi Tasarımına Birebir Uyumlu Modern Web Portalı Geliştir
- `tasarim/DESIGN_TOKENS_OZET.md` (ve yüklediğim BEKAssets design report) içindeki FSMVÜ kurumsal tasarım dilini **birebir** uygula:
  - Renkler: Ana Teal `#006580`, Koyu Teal `#004E63`, Navy `#02141C`, Kırmızı Vurgu `#F5333F`, Altın `#FCD17D`, Başarı Yeşili `#2F9E44`, Zemin `#F4F7FA` / `#FFFFFF` / `#F6F3EE` ve hero koyu teal gradyanı.
  - Fontlar: Başlıklarda `Plus Jakarta Sans` (300/700/800 kontrastlı modern başlıklar), gövdede `Inter` (400/600/700).
  - Köşe yuvarlaklıkları `12px–24px`, modern yumuşak gölgeler, ferah ve kurumsal yükseköğretim görünümü (asla ucuz/jenerik şablon gibi görünmesin).
- **Tamamen 0 TL, tek tıkla bilgisayarda internetsiz bile açılabilen** (ör. temiz statik HTML/CSS/JS veya Vite build edilmiş tek klasör + `BASLAT.bat` ile tek tıkla tarayıcıda açılan) modern bir **FSMVÜ Öğrenci İşleri Mevzuat & Prosedür Portalı** oluştur. Portalda şu bölümler olsun:
  1. **Kurumsal Hero & Hızlı Arama Çubuğu:** Anında canlı arama (tüm yönetmelik, yönerge, usul-esas, kılavuz ve SSS içinde Türkçe karakter uyumlu `İ/i`, `ş/s`, `ğ/g` anlık filtreleme + vurgulama).
  2. **"Yapay Zekâya Sor (Gemini Not Defteri)" Ana Kartı:** Kullanıcının kendi paylaşım linkini kolayca ayarlayabileceği (`config.js` veya arayüz ayar butonu) tek tıkla Gemini Not Defteri başlatıcısı + tıklanınca panoya kopyalanan hazır 12 sık soru örneği (hem personel hem öğrenci modu sekmeli!).
  3. **2026-2027 Canlı Akademik Takvim Geri Sayım ve Zaman Çizelgesi:** Bugünün tarihine göre "Şu An Aktif / Sıradaki Kritik Tarihler" kartları (Finaller, Bütünleme Seçimi, İmzalı Not Teslimi, Azami Süre Ek Sınavları) + `.ics` takvime ekleme indirme butonu!
  4. **Kategorize Mevzuat & Kılavuz Kütüphanesi:** Yönetmelikler, Yönergeler, Usul ve Esaslar, Kılavuzlar, KYS Formları — her kartta belge özeti, kategori rozeti, yerel PDF açma ve resmî web linki.
  5. **Personel İçin Tek Tıkla "XXXXX Kişisel Veri Gizle" Aracı (Portal İçi Sekme):** Personel dilekçe veya KYS metnini yapıştırdığında tamamen tarayıcı içinde (internete hiç veri göndermeden!) T.C. Kimlik No, telefon, e-posta ve öğrenci numarasını `XXXXX` hâline getirip tek tıkla kopyalayabilsin.
  6. **Kaynak Güncelleme & NotebookLM Paketleme Rehberi Sekmesi:** Ekibin yeni bir yönetmelik çıktığında tek tıkla belgeleri güncelleyip NotebookLM'e nasıl atacağını 3 basit adımda gösteren kılavuz.

### 3. Tek Tıkla Çalıştırma ve Güncelleme Kolaylığı
- Proje köküne çalışma arkadaşlarımın kod bilmeden kullanabileceği **`PORTALI_AC.bat`** (portalı tarayıcıda açar) ve **`KAYNAKLARI_GUNCELLE.bat`** (resmî FSMVÜ kaynaklarını tazeleyip NotebookLM paketini yeniler) dosyalarını ekle.
- Tüm metinler sade, anlaşılır, gündelik Türkçe olsun; teknik jargon kullanma.

### 4. Kapsamlı Test ve Görsel Doğrulama
- Uygulamayı gerçek tarayıcıda aç, masaüstü ve mobil görünümlerini ekran görüntüsüyle kontrol et; arama, filtreleme, Türkçe karakter eşleştirme, PDF bağlantıları, `.ics` indirme ve `XXXXX` gizleme aracının hatasız çalıştığını doğrula.
- Sonunda bana çalışma arkadaşlarımla paylaşabileceğim sade bir kullanım özeti ve Gemini Not Defteri'ne yüklemeye hazır dosyaların tam listesini sun.
```
