"""Fetch and verify official national higher-education legislation (Turkish Laws,
YOK framework regulations, and YOK Student Affairs guides) from mevzuat.gov.tr
and yok.gov.tr, store them under 01_NotDefteri_Kaynaklari/07_YOK_ve_Ust_Mevzuat/,
and idempotently register them in 00_envanter/kaynak_envanteri.json.
"""

from __future__ import annotations

import html as html_lib
import json
import re
import urllib.request
from datetime import datetime
from pathlib import Path
from typing import Any

from pypdf import PdfReader

ROOT = Path(__file__).resolve().parent.parent
OUT_DIR = ROOT / "01_NotDefteri_Kaynaklari" / "07_YOK_ve_Ust_Mevzuat"
INVENTORY_PATH = ROOT / "00_envanter" / "kaynak_envanteri.json"

UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) FSMVU-Mevzuat-Asistani/1.0"


PDF_SPECS: list[dict[str, Any]] = [
    {
        "id": "ust_kanun_2547",
        "category_label": "Kanunlar (Resmî Gazete)",
        "title": "2547 Sayılı Yükseköğretim Kanunu (Azami Süre, Ek Madde-1, Disiplin, Kayıt Dondurma)",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/1.5.2547.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=2547&MevzuatTur=1&MevzuatTertip=5",
        "filename": "KANUN_01_2547_Sayili_Yuksekogretim_Kanunu.pdf",
    },
    {
        "id": "ust_kanun_6698",
        "category_label": "Kanunlar (Resmî Gazete)",
        "title": "6698 Sayılı Kişisel Verilerin Korunması Kanunu (KVKK)",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/1.5.6698.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=6698&MevzuatTur=1&MevzuatTertip=5",
        "filename": "KANUN_02_6698_Sayili_Kisisel_Verilerin_Korunmasi_Kanunu_KVKK.pdf",
    },
    {
        "id": "ust_kanun_3071",
        "category_label": "Kanunlar (Resmî Gazete)",
        "title": "3071 Sayılı Dilekçe Hakkının Kullanılmasına Dair Kanun (30 Günlük Yasal Yanıt Süresi)",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/1.5.3071.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=3071&MevzuatTur=1&MevzuatTertip=5",
        "filename": "KANUN_03_3071_Sayili_Dilekce_Hakkinin_Kullanilmasina_Dair_Kanun.pdf",
    },
    {
        "id": "ust_kanun_4982",
        "category_label": "Kanunlar (Resmî Gazete)",
        "title": "4982 Sayılı Bilgi Edinme Hakkı Kanunu (15 İş Günü Yanıt Süresi)",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/1.5.4982.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=4982&MevzuatTur=1&MevzuatTertip=5",
        "filename": "KANUN_04_4982_Sayili_Bilgi_Edinme_Hakki_Kanunu.pdf",
    },
    {
        "id": "ust_kanun_7179",
        "category_label": "Kanunlar (Resmî Gazete)",
        "title": "7179 Sayılı Askeralma Kanunu (Madde 20 Öğrenci Askerlik Erteleme ve Tecil Esasları)",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/1.5.7179.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=7179&MevzuatTur=1&MevzuatTertip=5",
        "filename": "KANUN_05_7179_Sayili_Askeralma_Kanunu_Ogrenci_Tecil.pdf",
    },
    {
        "id": "ust_yok_lisansustu",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "YÖK Lisansüstü Eğitim ve Öğretim Yönetmeliği (Çerçeve Yönetmelik)",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/yonetmelik/7.5.21510.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=21510&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_01_Lisansustu_Egitim_ve_Ogretim_Cerceve_Yonetmeligi.pdf",
    },
    {
        "id": "ust_yok_dgs",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Meslek Yüksekokulları ve Açıköğretim Ön Lisans Mezunlarının Lisans Öğrenimine Devamları Hakkında Yönetmelik (DGS)",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/yonetmelik/7.5.8315.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=8315&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_02_MYO_ve_AOF_Mezunlari_DGS_Lisans_Devam_Yonetmeligi.pdf",
    },
    {
        "id": "ust_yok_onlisans_diploma",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Lisans Öğrenimlerini Tamamlamayan veya Tamamlayamayanların Ön Lisans Diploması Almaları Hakkında Yönetmelik",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/yonetmelik/7.5.8308.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=8308&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_03_Lisans_Tamamlamayanlarin_Onlisans_Diplomasi_Almalari_Yonetmeligi.pdf",
    },
    {
        "id": "ust_yok_denklik",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Yurtdışı Yükseköğretim Diplomaları Tanıma ve Denklik Yönetmeliği",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/yonetmelik/7.5.24138.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=24138&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_04_Yurtdisi_Yuksekogretim_Diplomalari_Tanima_ve_Denklik_Yonetmeligi.pdf",
    },
    {
        "id": "ust_yok_yabancidil",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Yükseköğretim Kurumlarında Yabancı Dil Öğretimi ve Yabancı Dille Öğretim Yapılmasında Uyulacak Esaslara İlişkin Yönetmelik",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/yonetmelik/7.5.21475.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=21475&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_05_Yabanci_Dil_Ogretimi_ve_Yabanci_Dille_Ogretim_Yonetmeligi.pdf",
    },
    {
        "id": "ust_yok_ortak_program",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Yükseköğretim Kurumlarının Yurt Dışı Yükseköğretim Kurumlarıyla Ortak Eğitim Öğretim Programlarına Dair Yönetmelik",
        "url": "https://www.mevzuat.gov.tr/MevzuatMetin/yonetmelik/7.5.22912.pdf",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=22912&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_06_Yurt_Disi_Ortak_Egitim_Ogretim_Programlari_Yonetmeligi.pdf",
    },
    {
        "id": "ust_yok_vakif_usul",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Vakıf Yükseköğretim Kurumları Kuruluş ve İşleyişine Dair Usul ve Esaslar",
        "url": "https://www.yok.gov.tr/documents/documents/6973748e0a1bb.pdf",
        "source_url": "https://www.yok.gov.tr/tr/page/mevzuat-aYrMB",
        "filename": "YOK_07_Vakif_Yuksekogretim_Kurumlari_Kurulus_ve_Isleyis_Usul_Esaslari.pdf",
    },
    {
        "id": "ust_yok_tyyc_diploma",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Yükseköğretim Kurumlarında Verilen Diplomalar, Diploma Eki ve Diğer Belgelerin Düzenlenmesine İlişkin Yönetmelik",
        "url": "https://www.mevzuat.gov.tr/File/GeneratePdf?mevzuatNo=39619&mevzuatTur=KurumVeKurulusYonetmeligi&mevzuatTertip=5",
        "fallback_html_url": "https://www.mevzuat.gov.tr/anasayfa/MevzuatFihristDetayIframe?MevzuatTur=7&MevzuatNo=39619&MevzuatTertip=5",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=39619&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_08_Diplomalar_Diploma_Eki_ve_Diger_Belgeler_Yonetmeligi.pdf",
    },
]


HTML_MD_SPECS: list[dict[str, Any]] = [
    {
        "id": "ust_yok_vakif_yon",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Vakıf Yükseköğretim Kurumları Yönetmeliği",
        "url": "https://www.mevzuat.gov.tr/anasayfa/MevzuatFihristDetayIframe?MevzuatTur=7&MevzuatNo=9768&MevzuatTertip=5",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=9768&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_09_Vakif_Yuksekogretim_Kurumlari_Yonetmeligi.md",
    },
    {
        "id": "ust_yok_engelliler",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Yükseköğretim Kurumları Engelliler Danışma ve Koordinasyon Yönetmeliği",
        "url": "https://www.mevzuat.gov.tr/anasayfa/MevzuatFihristDetayIframe?MevzuatTur=7&MevzuatNo=14214&MevzuatTertip=5",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=14214&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_10_Yuksekogretim_Kurumlari_Engelliler_Danisma_ve_Koordinasyon_Yonetmeligi.md",
    },
    {
        "id": "ust_yok_degisim",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "Yükseköğretim Kurumları Arasında Öğrenci ve Öğretim Üyesi Değişim Programına İlişkin Yönetmelik",
        "url": "https://www.mevzuat.gov.tr/anasayfa/MevzuatFihristDetayIframe?MevzuatTur=7&MevzuatNo=12883&MevzuatTertip=5",
        "source_url": "https://www.mevzuat.gov.tr/mevzuat?MevzuatNo=12883&MevzuatTur=7&MevzuatTertip=5",
        "filename": "YOK_11_Yuksekogretim_Kurumlari_Arasinda_Degisim_Programi_Yonetmeligi.md",
    },
    {
        "id": "ust_yok_resmi_sss",
        "category_label": "YÖK Üst Mevzuatı",
        "title": "YÖK Resmî Sıkça Sorulan Sorular (Yatay Geçiş, Ek Madde-1, Azami Süre, ÇAP, Kayıt Dondurma, Denklik, YÖKSİS)",
        "url": "https://www.yok.gov.tr/tr/page/sikca-sorulan-sorular-S1xXA",
        "source_url": "https://www.yok.gov.tr/tr/page/sikca-sorulan-sorular-S1xXA",
        "filename": "YOK_12_Resmi_Sikca_Sorulan_Sorular_ve_Uygulama_Rehberi.md",
    },
]


CRITICAL_OID_GUIDE_MD = """# YÖK Öğrenci İşleri Kritik Üst Mevzuat Uygulama Esasları Özeti

- **Kaynak Dayanakları:** 2547 Sayılı Yükseköğretim Kanunu (Madde 44, Madde 46, Madde 54, Ek Madde 1), 6698 Sayılı KVKK, 5510 Sayılı SSGSS Kanunu (Madde 3/10, 5/b, 60, 87/e), 7179 Sayılı Askeralma Kanunu (Madde 20), 3071 Sayılı Dilekçe Hakkı Kanunu, 4982 Sayılı Bilgi Edinme Hakkı Kanunu ve YÖK Genel Kurul Kararları.
- **Resmî Kaynak URL:** https://www.yok.gov.tr/tr/page/mevzuat-aYrMB

---

## 1. Normlar Hiyerarşisi (Öğrenci İşleri Uygulama Sırası)
Yükseköğretim işlemlerinde kural hiyerarşisi şu sırayla uygulanır:
1. **Kanunlar** (2547 Sayılı Yükseköğretim Kanunu, 6698 Sayılı KVKK, 7179 Sayılı Askeralma Kanunu, 5510 Sayılı SSGSS Kanunu, 3071 ve 4982 Sayılı Kanunlar).
2. **YÖK Çerçeve Yönetmelikleri ve Genel Kurul Kararları** (Resmî Gazete'de yayımlanan YÖK yönetmelikleri, Ek Madde-1 uygulama ilkeleri, Uzaktan Öğretim ve Yurt Dışından Öğrenci Kabul esasları).
3. **FSMVÜ Senato / Resmî Gazete Yönetmelikleri** (Ön Lisans ve Lisans Yönetmeliği, Lisansüstü Yönetmeliği).
4. **FSMVÜ Yönergeleri, Usul ve Esasları, 2026–2027 Akademik Takvimi ve Güncel Duyurular**.

Üniversite iç yönergesinde hüküm bulunmayan hallerde üst mevzuat (2547 sayılı Kanun ve ilgili YÖK Yönetmelikleri/Kararları) doğrudan uygulanır.

## 2. 2547 Sayılı Kanun Ek Madde 1 — Merkezi Yerleştirme Puanıyla Yatay Geçiş Esasları
- Öğrencinin kayıt olduğu yıldaki merkezi yerleştirme puanı (YKS/TYT/AYT/YDT), geçmek istediği diploma programının o yılki taban puanına eşit veya yüksek ise, hazırlık sınıfı dâhil ara sınıflar ve son sınıf dâhil her sınıfta geçiş başvurusu yapılabilir.
- **Tek Seferlik Kullanım ve Geri Dönüş:** Öğrenciler Ek Madde 1 kapsamında sadece **bir kez** yatay geçiş yapabilir; ancak Ek Madde 1 ile geçiş yaptıktan sonra tekrar başvuru dönemi içinde daha önce kayıtlı oldukları yükseköğretim kurumuna geri dönüş yapabilirler.
- **Başarı / Başarısızlık Şartı Yoktur:** Ek Madde 1 geçişinde not ortalaması (GANO) veya ders başarısı şartı aranmaz; öğrencinin hazırlıkta başarısız olması veya alttan dersi bulunması başvuruya engel değildir.
- **Kontenjan:** İlgili programın ÖSYS/YKS kılavuzunda öngörülen öğrenci kontenjanının %30'u kadar (Güz) / YÖK tarafından belirlenen oranlarda (Bahar dönemi açılırsa) kontenjan ayrılır.
- **İntibak ve Azami Süre:** Geçiş yapılan programın müfredatına göre muafiyet ve intibak işlemleri ilgili Fakülte/MYO Yönetim Kurulu kararıyla yapılır; önceki programda geçirilen öğrenim süresi 2547 Madde 44 kapsamında azami süreden düşülür (ancak aynı düzeyde farklı bir programa geçişte kalan süre hesabı YÖK kararları doğrultusunda yürütülür).

## 3. 2547 Sayılı Kanun Madde 44/c — Azami Öğrenim Süreleri ve Ek Sınavlar
- Öğrenciler, bir yıl süreli yabancı dil hazırlık sınıfı hariç, kayıt olduğu programa ilişkin derslerin verildiği dönemden başlamak üzere her dönem için kayıt yaptırıp yaptırmadığına bakılmaksızın:
  - **2 yıllık ön lisans** programlarını azami **4 yıl** (8 yarıyıl),
  - **4 yıllık lisans** programlarını azami **7 yıl** (14 yarıyıl),
  - **5 yıllık lisans** programlarını azami **8 yıl**,
  - **6 yıllık lisans** programlarını azami **9 yıl** içinde tamamlamak zorundadır.
- **Ek Sınav Hakkı (1. ve 2. Ek Sınav):** Azami süre sonunda mezun olamayan son sınıf öğrencilerine, başarısız oldukları bütün dersler için **iki ek sınav hakkı** verilir.
- **Ek Süre:** Bu sınavlar sonunda başarısız ders sayısını **5 derse** indirenlere bu 5 ders için **3 yarıyıl**, ek sınavları almadan 5 derse kadar başarısız olan öğrencilere **4 yarıyıl**; bir dersten başarısız olanlara ise öğrencilik hakkından yararlanmaksızın sınırsız sınav hakkı tanınır.
- **Hiç Alınmamış Dersler:** Öğrencinin hiç almadığı veya devam şartını yerine getirmediği dersler için ek sınav hakkı ve uygulama şartları 2547 Madde 44/c ile FSMVÜ Ek Sınav ve Ek Süre Uygulama Esasları birlikte değerlendirilerek yürütülür.

## 4. 2547 Sayılı Kanun Madde 54 — Öğrenci Disiplin İşlemleri (7437 Sayılı Kanun Güncellemesi)
- 2023 yılında yürürlüğe giren 7437 sayılı Kanun ile öğrenci disiplin suç ve cezaları doğrudan **2547 sayılı Kanun Madde 54** içinde yasal güvenceye bağlanmıştır.
- **Disiplin Cezaları:** Kınama, Yükseköğretim Kurumundan Bir Haftadan Bir Aya Kadar Uzaklaştırma, Bir Yarıyıl Uzaklaştırma, İki Yarıyıl Uzaklaştırma ve Yükseköğretim Kurumundan Çıkarma.
- **Soruşturma Süreleri ve Savunma Hakkı:** Disiplin soruşturmasına olayın öğrenilmesinden itibaren derhal başlanır; öğrenciye en az **7 gün** süre tanınarak yazılı savunma hakkı verilmeden disiplin cezası verilemez.
- **İtiraz:** Disiplin amirleri ve kurullarınca verilen cezalara karşı **15 gün** içinde Üniversite Yönetim Kuruluna itiraz edilebilir; itiraz üzerine 15 gün içinde karar verilir.

## 5. 5510 Sayılı SSGSS Kanunu — Öğrenci Staj Sigortası (Madde 5/b & 87/e) ve Genel Sağlık Sigortası (GSS)
- **Zorunlu Staj İş Kazası ve Meslek Hastalığı Sigortası (5510 m.5/b & m.87/e):** Yükseköğrenimleri sırasında **zorunlu staja** tabi tutulan veya kısmi zamanlı çalışan öğrencilerin iş kazası ve meslek hastalığı sigortası primleri, öğrenim gördükleri yükseköğretim kurumu (üniversite) tarafından SGK'ya bildirilir ve ödenir.
- **Genel Sağlık Sigortası (GSS) Bakmakla Yükümlü Yaş Sınırı (5510 m.3/10):** Yükseköğrenim gören öğrenciler **25 yaşını dolduruncaya kadar** anne/babası üzerinden sağlık yardımından yararlanabilir; aktif öğrencilik bilgisi YÖKSİS üzerinden SGK'ya otomatik iletilir. Kayıt dondurma veya mezuniyet/ilişik kesme durumlarında SGK bildirimi YÖKSİS statüsü üzerinden güncellenir.

## 6. 7179 Sayılı Askeralma Kanunu (Madde 20) — Öğrenci Askerlik Erteleme (Tecil)
- Ön lisans ve lisans düzeyinde öğrenim gören öğrencilerin askerlikleri, mezun oluncaya veya ilişikleri kesilinceye kadar **28 yaşını** doldurdukları yılın sonuna kadar ertelenebilir.
- Yüksek lisans ve doktora (lisansüstü) öğrencilerinin askerlikleri **32 yaşını** doldurdukları yılın sonuna kadar ertelenebilir.
- **Aynı Düzeyde İkinci Diploma Kuralı:** Bitirdiği eğitim-öğretim kurumunun dengi veya daha alt düzeyde bir başka programa kayıt yaptıranların askerlikleri bu yeni kayıt nedeniyle tekrar ertelenmez (örneğin bir lisans mezununun ikinci bir lisans veya ön lisans programına kaydı yeni tecil hakkı doğurmaz).
- **YÖKSİS-ASAL Otomatik Bildirimi:** Öğrencilerin kayıt, mezuniyet ve ilişik kesme bilgileri YÖKSİS üzerinden Millî Savunma Bakanlığı (ASAL) sistemine aktarılır; e-Devlet'te görünmeyen ertelemeler için Öğrenci İşleri Direktörlüğü tarafından YÖKSİS durum kontrolü ve EK-C2 belgesi / bildirim işlemi yapılır.

## 7. 6698 Sayılı KVKK — Öğrenci İşleri Veri Gizliliği ve Veli / Üçüncü Kişi Talepleri
- **18 Yaşını Doldurmuş Öğrenci Verileri:** 18 yaşını doldurmuş (reşit) bir üniversite öğrencisinin not dökümü (transkript), devam durumu, disiplin kaydı, kayıt/ilişik durumu ve iletişim bilgileri **kişisel veri** niteliğindedir.
- **Veliye / Üçüncü Kişiye Bilgi Paylaşımı:** Öğrencinin açık rızası veya noter onaylı vekâletnamesi bulunmadıkça anne, baba, eş veya üçüncü kişilere öğrencinin ders, not, devam veya kayıt bilgileri telefonla, e-postayla veya yüz yüze paylaşılamaz.
- **Özel Nitelikli Veriler (KVKK m.6):** Sağlık raporları, ICD-10 tanı bilgileri, engellilik raporları ve disiplin kayıtları özel nitelikli veri olup yalnızca yetkili birimlerce işlenir ve üçüncü taraf bulut/yapay zekâ araçlarına kesinlikle maskelenmeden aktarılmaz.

## 8. 3071 Sayılı Dilekçe Kanunu & 4982 Sayılı Bilgi Edinme Hakkı Kanunu — Yasal Yanıt Süreleri
- **3071 Sayılı Dilekçe Kanunu (Madde 7):** Yetkili makamlara verilen öğrenci/vatandaş dilekçelerinin sonucu hakkında en geç **30 gün** içinde gerekçeli olarak yanıt verilmesi yasal zorunluluktur.
- **4982 Sayılı Bilgi Edinme Hakkı Kanunu (Madde 11):** Bilgi edinme başvurularına en geç **15 iş günü** içinde (başka bir birimin görüşü gerekiyorsa en geç **30 iş günü** içinde) yazılı veya elektronik ortamda cevap verilir.

## 9. YÖK Uzaktan Öğretim ve Yurt Dışından Öğrenci Kabulü (TR-YÖS) Temel İlkeleri
- **Uzaktan Öğretim:** YÖK Usul ve Esasları gereği örgün programlardaki derslerin toplam AKTS'sinin en fazla **%30'u** (YÖK tarafından belirlenen güncel oranlar dâhilinde) uzaktan öğretim yoluyla verilebilir; ölçme-değerlendirme ve gözetimli sınav esasları ilgili Senato kararlarıyla belirlenir.
- **Yurt Dışından Öğrenci Kabulü:** Uluslararası öğrenci kabulünde ÖSYM tarafından yapılan **TR-YÖS** ve Senato tarafından kabul edilen uluslararası sınav/diploma türleri esas alınır; kabul edilen öğrencilerin ikamet izni ve pasaport/kimlik güncellemeleri Göç İdaresi Başkanlığı ve YÖKSİS protokolleri çerçevesinde takip edilir.
"""


def fetch_bytes(url: str, timeout: int = 28) -> tuple[bytes, str]:
    req = urllib.request.Request(url, headers={"User-Agent": UA})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.read(), (resp.headers.get("Content-Type") or "")


def html_to_clean_markdown(raw_html: str, title: str, source_url: str) -> str:
    body = re.sub(r"<(script|style|noscript|nav|header|footer)[^>]*>.*?</\1>", " ", raw_html, flags=re.I | re.S)
    body = re.sub(r"<h[1-3][^>]*>(.*?)</h[1-3]>", lambda m: f"\n\n## {re.sub(r'<[^>]+>', ' ', m.group(1)).strip()}\n\n", body, flags=re.I | re.S)
    body = re.sub(r"<h[4-6][^>]*>(.*?)</h[4-6]>", lambda m: f"\n\n### {re.sub(r'<[^>]+>', ' ', m.group(1)).strip()}\n\n", body, flags=re.I | re.S)
    body = re.sub(r"<(br|p|div|li|tr)[^>]*>", "\n", body, flags=re.I)
    body = re.sub(r"<[^>]+>", " ", body)
    body = html_lib.unescape(body).replace("\u00a0", " ")
    lines = [re.sub(r"[ \t]+", " ", ln).strip() for ln in body.splitlines()]
    cleaned = "\n".join(lines)
    cleaned = re.sub(r"\n{3,}", "\n\n", cleaned).strip()
    return (
        f"# {title}\n\n"
        f"- **Resmî Kaynak URL:** {source_url}\n"
        f"- **Senkronizasyon Tarihi:** {datetime.now().strftime('%Y-%m-%d')}\n\n"
        f"---\n\n{cleaned}\n"
    )


def inspect_pdf(path: Path) -> tuple[int, bool, int]:
    reader = PdfReader(str(path))
    pages = len(reader.pages)
    total_chars = 0
    for p in reader.pages:
        total_chars += len((p.extract_text() or "").strip())
    return pages, total_chars >= 80, total_chars


def main() -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    new_entries: list[dict[str, Any]] = []
    failures: list[str] = []

    # 1. Download official PDFs (with fallback to HTML Markdown if GeneratePdf fails)
    for spec in PDF_SPECS:
        dest = OUT_DIR / spec["filename"]
        try:
            data, _ = fetch_bytes(spec["url"], timeout=35)
            if not data.startswith(b"%PDF"):
                raise ValueError("Response did not start with %PDF")
            dest.write_bytes(data)
            pages, searchable, chars = inspect_pdf(dest)
            rel = dest.relative_to(ROOT).as_posix()
            new_entries.append(
                {
                    "id": spec["id"],
                    "category": "07_YOK_ve_Ust_Mevzuat",
                    "category_label": spec["category_label"],
                    "type": "pdf",
                    "title": spec["title"],
                    "file": rel,
                    "ready_file": dest.name,
                    "source_url": spec["source_url"],
                    "size_bytes": dest.stat().st_size,
                    "pages": pages,
                    "searchable": searchable,
                    "text_chars": chars,
                    "status": "OK",
                }
            )
            print(f"[OK PDF] {spec['id']} ({pages} pages, {chars} chars)")
        except Exception as exc:
            fb_url = spec.get("fallback_html_url")
            if fb_url:
                try:
                    raw_bytes, _ = fetch_bytes(fb_url, timeout=25)
                    md_text = html_to_clean_markdown(raw_bytes.decode("utf-8", errors="ignore"), spec["title"], spec["source_url"])
                    md_dest = dest.with_suffix(".md")
                    md_dest.write_text(md_text, encoding="utf-8")
                    rel = md_dest.relative_to(ROOT).as_posix()
                    new_entries.append(
                        {
                            "id": spec["id"],
                            "category": "07_YOK_ve_Ust_Mevzuat",
                            "category_label": spec["category_label"],
                            "type": "markdown",
                            "title": spec["title"],
                            "file": rel,
                            "ready_file": md_dest.name,
                            "source_url": spec["source_url"],
                            "size_bytes": md_dest.stat().st_size,
                            "pages": 1,
                            "searchable": True,
                            "text_chars": len(md_text),
                            "status": "OK",
                        }
                    )
                    print(f"[OK FALLBACK MD] {spec['id']} ({len(md_text)} chars)")
                    continue
                except Exception as fb_exc:
                    failures.append(f"{spec['id']}: {exc} / fallback: {fb_exc}")
            else:
                failures.append(f"{spec['id']}: {exc}")

    # 2. Download official full-text HTML pages and convert to clean Markdown
    for spec in HTML_MD_SPECS:
        dest = OUT_DIR / spec["filename"]
        try:
            raw_bytes, _ = fetch_bytes(spec["url"], timeout=25)
            raw_html = raw_bytes.decode("utf-8", errors="ignore")
            md_text = html_to_clean_markdown(raw_html, spec["title"], spec["source_url"])
            if len(md_text) < 400:
                raise ValueError(f"Extracted text too short ({len(md_text)} chars)")
            dest.write_text(md_text, encoding="utf-8")
            rel = dest.relative_to(ROOT).as_posix()
            new_entries.append(
                {
                    "id": spec["id"],
                    "category": "07_YOK_ve_Ust_Mevzuat",
                    "category_label": spec["category_label"],
                    "type": "markdown",
                    "title": spec["title"],
                    "file": rel,
                    "ready_file": dest.name,
                    "source_url": spec["source_url"],
                    "size_bytes": dest.stat().st_size,
                    "pages": 1,
                    "searchable": True,
                    "text_chars": len(md_text),
                    "status": "OK",
                }
            )
            print(f"[OK MD] {spec['id']} ({len(md_text)} chars)")
        except Exception as exc:
            failures.append(f"{spec['id']}: {exc}")

    # 3. Write structured critical Student Affairs upper-legislation guide
    guide_dest = OUT_DIR / "YOK_13_Ogrenci_Isleri_Kritik_Ust_Mevzuat_Uygulama_Esaslari.md"
    guide_dest.write_text(CRITICAL_OID_GUIDE_MD.strip() + "\n", encoding="utf-8")
    new_entries.append(
        {
            "id": "ust_oid_uygulama_rehberi",
            "category": "07_YOK_ve_Ust_Mevzuat",
            "category_label": "YÖK Üst Mevzuatı",
            "type": "markdown",
            "title": "YÖK Öğrenci İşleri Kritik Uygulama Esasları (Ek Madde-1, 2547 Madde 44 & 54, 5510 Staj/GSS, 7179 Tecil ve KVKK)",
            "file": guide_dest.relative_to(ROOT).as_posix(),
            "ready_file": guide_dest.name,
            "source_url": "https://www.yok.gov.tr/tr/page/mevzuat-aYrMB",
            "size_bytes": guide_dest.stat().st_size,
            "pages": 1,
            "searchable": True,
            "text_chars": len(CRITICAL_OID_GUIDE_MD),
            "status": "OK",
        }
    )
    print(f"[OK GUIDE] ust_oid_uygulama_rehberi ({len(CRITICAL_OID_GUIDE_MD)} chars)")

    # 4. Idempotently merge into 00_envanter/kaynak_envanteri.json
    inv = json.loads(INVENTORY_PATH.read_text(encoding="utf-8"))
    existing_items: list[dict[str, Any]] = inv.get("items", [])
    by_id = {it["id"]: it for it in existing_items}
    ordered_ids = [it["id"] for it in existing_items]

    for entry in new_entries:
        if entry["id"] not in by_id:
            ordered_ids.append(entry["id"])
        by_id[entry["id"]] = entry

    merged = [by_id[i] for i in ordered_ids]
    inv["generated_at"] = datetime.now().strftime("%Y-%m-%d")
    inv["items"] = merged
    inv["total_items"] = len(merged)
    inv["ok_pdfs"] = sum(1 for x in merged if x.get("type") == "pdf" and x.get("status") == "OK")
    inv["ok_markdowns"] = sum(1 for x in merged if x.get("type") == "markdown" and x.get("status") == "OK")
    INVENTORY_PATH.write_text(json.dumps(inv, ensure_ascii=False, indent=2), encoding="utf-8")

    print(
        f"\n[SUMMARY] External fetched: {len(new_entries)}/18 | Failures: {len(failures)} | "
        f"Total Inventory: {inv['total_items']} (PDF={inv['ok_pdfs']}, MD={inv['ok_markdowns']})"
    )
    if failures:
        print("[FAILURES]:")
        for f in failures:
            print("  -", f)
        if len(failures) > 3:
            raise SystemExit(2)


if __name__ == "__main__":
    main()
