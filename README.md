# FSMVÜ Öğrenci İşleri — Mevzuat, Duyuru ve Prosedür Asistanı

Fatih Sultan Mehmet Vakıf Üniversitesi (FSMVÜ) Öğrenci İşleri Direktörlüğü için geliştirilmiş **0 TL ek masraflı**, **KVKK uyumlu (sıfır kişisel veri)**, Windows 10/11 uyumlu tek parça masaüstü yapay zekâ bilgi merkezi.

## Kurulum (Personel Bilgisayarları İçin)
1. Sağ taraftaki **[Releases → En Son Sürüm](https://github.com/mrmahmutgok/fsmvu-mevzuat-asistani/releases/latest)** sayfasından **`FSMVU_Mevzuat_Asistani_Kurulum_vX.X.X.exe`** dosyasını indirin.
2. Çift tıklayıp kurun (yönetici şifresi gerektirmez; Windows 10/11 uyumludur).
3. Yeni sürüm yayınlandığında program **her açılışta GitHub üzerinden otomatik kontrol eder**, SHA-256 güvenlik doğrulamasıyla tek tıkla güncellenir.

## Temel Özellikler
- **Etkileşimli Yapay Zekâ Asistanı:** 50 resmî FSMVÜ yönetmelik/yönerge/kılavuz, 20+ canlı üniversite duyurusu ve 2026–2027 Akademik Takvimi üzerinden kaynak göstererek sohbet yanıtı (çevrimdışı 0 TL motor + ücretsiz Gemini `gemini-3.5-flash-lite` API desteği).
- **Canlı Kota Çubuğu & Multimodal Analiz:** Sohbet altında günlük/dakikalık kota takibi, `Ctrl+V` ekran görüntüsü yapıştırma ve yerel KVKK siyah bant sansür editörü.
- **Kurumsal E-Posta Merkezi (`@fsm.edu.tr`):** Gelen e-postaları 9 kategoride sınıflandırma, KVKK korumalı AI taslak üretimi ve insan onaylı gönderim + kalıcı Webmail penceresi.
- **Otomatik Üniversite Duyuru Tarayıcısı:** `ogrenci.fsm.edu.tr` ve `fsm.edu.tr` duyurularını otomatik tarar ve dizine ekler.
- **Çift Yönlü KVKK Aracı:** Kişisel verileri internete göndermeden `[AD_SOYAD]` / `XXXXX` yapar, yanıt gelince yerel olarak geri doldurur.
- **Çift Hesaplı Kalıcı NotebookLM:** Kurumsal ortak hesap ve kişisel Gmail profillerini birbirini kapatmadan ayrı uygulama pencerelerinde çalıştırır.

## Yeni Sürüm Yayınlama (Yönetici İçin)
Kök klasördeki `YENI_SURUM_YAYINLA.bat` dosyasına çift tıklayıp yeni sürüm numarasını (ör. `2.2.0`) girmeniz yeterlidir.
