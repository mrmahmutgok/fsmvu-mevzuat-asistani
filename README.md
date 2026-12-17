# FSMVÜ Öğrenci İşleri — Mevzuat, Duyuru ve Prosedür Asistanı (`v1.0.0`)

Fatih Sultan Mehmet Vakıf Üniversitesi (FSMVÜ) Öğrenci İşleri Direktörlüğü için geliştirilmiş **0 TL ek masraflı**, **KVKK korumalı**, Windows 10/11 uyumlu tek parça dijital imzalı masaüstü mevzuat ve iletişim asistanı.

> **Geliştiren:** **Mahmut GÖK** — *Öğrenci İşleri Büro Görevlisi (Dijitalleştirme ve Teknoloji Süreçleri)*

## Kurulum (Personel Bilgisayarları İçin)
1. **[Releases → En Son Sürüm](https://github.com/mrmahmutgok/fsmvu-mevzuat-asistani/releases/latest)** sayfasından **`FSMVU_Mevzuat_Asistani_Kurulum_v1.0.0.exe`** dosyasını indirin.
2. Çift tıklayıp kurun (yönetici şifresi gerektirmez; Windows 10/11 uyumludur).
3. Programı açtığınızda üst bildirimden **`@fsm.edu.tr ile Giriş Yap`** düğmesine tıklayın — kurumsal e-postalar, Ortak Drive duyuruları ve paylaşımlı ayarlar ek şifre oluşturmadan otomatik yüklenir.
4. Yeni derleme yayınlandığında uygulama **her açılışta otomatik kontrol eder** ve **Ed25519 + SHA-256 dijital imza doğrulamasıyla** tek tıkla güncellenir.

## Temel Özellikler
- **67 Doğrulanmış Resmî Mevzuat & 30 Anlık Hazır Cevap:** FSMVÜ yönetmelikleri, yönergeleri, uygulama esasları, 2547 sayılı Kanun, YÖK üst mevzuatı, KVKK, Askeralma ve 2026–2027 Akademik Takvimi madde bazlı dizinlenmiştir. Tıklanabilir mevzuat dayanakları orijinal madde metnini ve PDF sayfasını anında açar.
- **Sıfır-Disk KVKK Koruması & Çevrimdışı Belge Okuma:** Sohbet ve e-posta taslak üretiminde öğrenci adı, T.C. kimlik no, öğrenci no, telefon, IBAN ve sağlık bilgileri bilgisayardan çıkmadan otomatik gizlenir. Yapıştırılan dilekçe/ekran görüntüleri (`Ctrl+V`) buluta görsel olarak gönderilmez; yerleşik Windows çevrimdışı okuma (`Windows.Media.Ocr`) ile bilgisayarda metne çevrilir.
- **Kurumsal `@fsm.edu.tr` E-Posta Merkezi (Taslak Modu):** Ek uygulama şifresi olmadan Gmail ile bağlanır; PDF, Word ve Excel eklerini açar/kaydeder, ortak birim grubu (`ogrenci@fsm.edu.tr`) koruma kilidi ile yanlışlıkla toplu yanıt oluşmasını engeller, 10 personel arası canlı inceleme kilidi tutar ve yanıtları **kurumsal FSMVÜ imzanızla Gmail Taslaklar** klasörüne kaydeder.
- **4 Resmî ÖİDB Hesaplayıcı:** 2547 m.44/c Azami Süre & Ek Sınav, Burs/İndirim Devamlılık Simülatörü, Yatay Geçiş / Ek Madde-1 Ön Kontrolü ve Resmî YÖK 4'lük ↔ 100'lük Not Dönüşümü.
- **7/24 Ortak Drive & Yükseköğretim Duyuru Eşitlemesi:** Yalnızca yükseköğretim ve öğrenci işlerini ilgilendiren FSMVÜ, YÖK ve Resmî Gazete duyurularını süzerek sunar.
- **Koyu Mod, Banko Başı Ekran Gizliliği (`Ctrl+Shift+H`) ve Görsel İmza Stüdyosu:** Resmî FSMVÜ logolu kurumsal imza veya kendi `.png`/`.jpg` imza görselinizi tek tıkla tanımlayabilirsiniz.

## Güvenlik ve Gizlilik
- Bu kamuya açık depoda **sıfır API anahtarı**, **sıfır OAuth gizli anahtarı** ve **sıfır kişisel öğrenci verisi** bulunur.
- Her derleme ve yayın öncesinde `scripts/secret-scan.ps1` otomatik taraması ve `--self-test` doğrulama paketi çalıştırılır.
