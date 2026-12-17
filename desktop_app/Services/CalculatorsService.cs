using System.Globalization;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Deterministic, zero-hallucination Student Affairs calculation engine.
/// Never delegates arithmetic, statutory max periods (2547 m.44/c), scholarship continuity,
/// transfer eligibility, or official YÖK 4.0 <-> 100 grade conversion to an LLM.
/// </summary>
public sealed class CalculatorsService
{
    private static readonly CultureInfo TrCulture = new("tr-TR");

    /// <summary>
    /// 1) 2547 Sayılı Kanun m.44/c Azami Öğrenim Süresi & Ek Sınav Hakkı Hesaplayıcısı
    /// </summary>
    public CalculatorResultDto CalculateAzamiSure(
        int normalYears,
        int entryYear,
        int currentAcademicYear,
        int prepYearsSpent,
        int frozenSemesters,
        int remainingFailedCourses)
    {
        normalYears = Math.Clamp(normalYears, 2, 6);
        prepYearsSpent = Math.Clamp(prepYearsSpent, 0, 2);
        frozenSemesters = Math.Clamp(frozenSemesters, 0, 12);
        remainingFailedCourses = Math.Max(0, remainingFailedCourses);
        if (entryYear < 2000 || entryYear > currentAcademicYear)
        {
            return new CalculatorResultDto
            {
                CalculatorName = "2547 m.44/c Azami Süre ve Ek Sınav Hesaplayıcısı",
                VerdictBadge = "Uygun Değil",
                SummaryTitle = $"Geçersiz kayıt yılı ({entryYear})",
                ExplanationMarkdown = $"Kayıt / giriş yılı **2000 ile {currentAcademicYear}** arasında geçerli bir yıl olmalıdır.",
                LegalBasis = "2547 Sayılı Yükseköğretim Kanunu m.44/c",
                Breakdown = new() { new("Girilen Kayıt Yılı", entryYear.ToString()) }
            };
        }

        int maxYears = normalYears switch
        {
            2 => 4,
            4 => 7,
            5 => 8,
            6 => 9,
            _ => normalYears + 3
        };

        int maxSemesters = maxYears * 2;
        int elapsedTotalYears = Math.Max(0, currentAcademicYear - entryYear);
        int elapsedProgramSemesters = Math.Max(0, (elapsedTotalYears * 2) - (prepYearsSpent * 2) - frozenSemesters);
        int remainingSemesters = maxSemesters - elapsedProgramSemesters;
        int maxEndAcademicYear = entryYear + maxYears + prepYearsSpent + (int)Math.Ceiling(frozenSemesters / 2.0);

        string verdict;
        string summary;
        string explanation;

        if (remainingSemesters > 0)
        {
            verdict = "Uygun";
            summary = $"Azami öğrenim süresi içinde ({remainingSemesters} yarıyıl kaldı)";
            explanation =
                $"Öğrenci **{normalYears} yıllık** programın **{maxYears} yıllık ({maxSemesters} yarıyıl)** azami öğrenim süresi içindedir.\n\n" +
                $"- Hazırlık sınıfında geçirilen **{prepYearsSpent} yıl** ve onaylı kayıt dondurma (**{frozenSemesters} yarıyıl**) azami süreden **düşülmüştür**.\n" +
                $"- Azami sürenin dolacağı akademik yıl: **{maxEndAcademicYear - 1}–{maxEndAcademicYear}** sonu.\n" +
                $"- Henüz ek sınav aşamasına geçilmemiştir; normal kayıt yenileme devam eder.";
        }
        else
        {
            if (remainingFailedCourses <= 0)
            {
                verdict = "Bilgi";
                summary = "Azami süre dolmuş — Kalan başarısız ders sayısı girilerek ek sınav hakkı belirlenir";
                explanation = "Azami öğrenim süresi tamamlanmıştır. Mezuniyet için kalan başarısız/alınmamış ders sayısını girerek 1. ve 2. Ek Sınav + Ek Süre haklarını hesaplayabilirsiniz.";
            }
            else if (remainingFailedCourses == 1)
            {
                verdict = "Koşullu";
                summary = "Azami süre dolmuş (1 ders) — 2 Ek Sınav + Sınırsız Sınav Hakkı";
                explanation =
                    "Azami süre sonunda yalnızca **1 (tek) dersten** başarısız kalan öğrenciye 2547 m.44/c uyarınca:\n\n" +
                    "1. Önce başarısız olduğu ders için **2 (iki) ek sınav hakkı** verilir.\n" +
                    "2. Tek dersten başarısız durumda olan öğrencilere öğrencilik haklarından yararlanmaksızın **sınırsız sınav hakkı** tanınır.";
            }
            else if (remainingFailedCourses <= 5)
            {
                verdict = "Koşullu";
                summary = $"Azami süre dolmuş — 2 Ek Sınav Hakkı + {remainingFailedCourses} ders için 3–4 Yarıyıl Ek Süre";
                explanation =
                    $"Azami süre sonunda başarısız olunan **{remainingFailedCourses} ders** için 2547 sayılı Kanun m.44/c uyarınca:\n\n" +
                    "1. Önce başarısız olunan tüm dersler için **2 (iki) ek sınav hakkı** (1. Ek Sınav ve 2. Ek Sınav) verilir.\n" +
                    "2. Bu ek sınavlar sonunda başarısız ders sayısı **5 ve altına** inmişse **3 yarıyıl** (ek sınavlara girmeden doğrudan 5 derse kadar başarısız olanlara **4 yarıyıl**) ek süre tanınır.\n" +
                    "3. Sadece **1 (tek) dersten** başarısız olan öğrencilere ise öğrencilik haklarından yararlanmaksızın **sınırsız sınav hakkı** verilir.";
            }
            else
            {
                verdict = "Koşullu";
                summary = $"Azami süre dolmuş ({remainingFailedCourses} ders) — Önce 2 Ek Sınav Hakkı";
                explanation =
                    $"Azami süre sonunda **{remainingFailedCourses} dersten** başarısız/alınmamış ders bulunan öğrenciye 2547 m.44/c gereği:\n\n" +
                    "1. Öncelikle devam şartını yerine getirdiği başarısız derslerden **2 (iki) ek sınav hakkı** verilir.\n" +
                    "2. İki ek sınav sonunda başarısız ders sayısını **5 ve altına düşürürse** **3 yarıyıl ek süre** hakkı kazanır.\n" +
                    "3. İki ek sınav sonunda başarısız ders sayısı **6 veya daha fazla** kalırsa (uygulamalı/hiç alınmamış dersler dahil kontrol edilerek) kayıt silme işlemi uygulanır.";
            }
        }

        return new CalculatorResultDto
        {
            CalculatorName = "2547 m.44/c Azami Süre ve Ek Sınav Hesaplayıcısı",
            VerdictBadge = verdict,
            SummaryTitle = summary,
            ExplanationMarkdown = explanation,
            LegalBasis = "2547 Sayılı Yükseköğretim Kanunu m.44/c · FSMVÜ Ön Lisans ve Lisans Eğitim ve Öğretim Yönetmeliği",
            Breakdown = new()
            {
                new("Program Normal / Azami Süresi", $"{normalYears} yıl / {maxYears} yıl ({maxSemesters} yarıyıl)"),
                new("Hazırlık & Dondurma Hariç Kullanılan", $"{elapsedProgramSemesters} yarıyıl"),
                new("Kalan Azami Süre", remainingSemesters > 0 ? $"{remainingSemesters} yarıyıl" : "0 (Doldu — Ek Sınav Aşaması)"),
                new("Azami Süre Bitiş Akademik Yılı", $"{maxEndAcademicYear - 1}–{maxEndAcademicYear}")
            }
        };
    }

    /// <summary>
    /// 2) FSMVÜ Burs ve İndirim Devamlılık Simülatörü
    /// </summary>
    public CalculatorResultDto CalculateScholarshipContinuity(
        string scholarshipType,
        int normalYears,
        int completedProgramYears,
        int prepYearsSpent,
        bool hasDisciplinaryPenalty,
        bool isFrozenSemester,
        bool isCapOrYandal)
    {
        normalYears = Math.Clamp(normalYears, 2, 6);
        completedProgramYears = Math.Max(0, completedProgramYears);
        prepYearsSpent = Math.Clamp(prepYearsSpent, 0, 2);

        string friendlyType = scholarshipType switch
        {
            "OSYM_Tam" => "ÖSYM %100 Tam Burslu",
            "OSYM_Indirim" => "ÖSYM İndirimli (%50 / %25)",
            "Basari" => "Akademik Başarı Bursu",
            "Engelli" => "Engelli Öğrenci İndirimi",
            "Kardes" => "Kardeş / Personel İndirimi",
            _ => scholarshipType
        };

        bool isOsymEntry = scholarshipType is "OSYM_Tam" or "OSYM_Indirim";
        bool withinNormalDuration = completedProgramYears < normalYears;
        // Normal duration + at most 1 extra year (+2 semesters) for ÇAP/Yandal: 4-yr program => completedYears == 4 (5th year) is within +1 yr; 5 completed years (6th year) exceeds!
        bool withinCapExtension = isCapOrYandal && completedProgramYears < normalYears + 1;

        string verdict;
        string summary;
        var notes = new List<string>();

        if (hasDisciplinaryPenalty)
        {
            if (!isOsymEntry)
            {
                verdict = "Uygun Değil";
                summary = "Disiplin cezası nedeniyle kurum içi burs/indirim kesilme riski";
                notes.Add($"**{friendlyType}** gibi kurum içi destek/başarı bursları, disiplin cezası alınması hâlinde FSMVÜ Burs Yönergesi uyarınca kesilebilir.");
            }
            else
            {
                verdict = "Koşullu";
                summary = "Disiplin cezasının ağırlığına göre ÖSYM burs incelemesi gerekli";
                notes.Add("2547 m.54 uyarınca ağır disiplin cezası (uzaklaştırma/çıkarma) durumlarında ÖSYM giriş bursunun kesilmesi/devamı giriş yılı Burs Yönergesinden teyit edilmelidir.");
            }
        }
        else if (withinNormalDuration)
        {
            verdict = "Uygun";
            summary = $"{friendlyType} devamlılık şartları normal süre içinde sağlanıyor";
            notes.Add(isOsymEntry
                ? $"Öğrenci normal öğrenim süresi (**{normalYears} yıl**, tamamlanan: **{completedProgramYears} yıl**) içinde olduğundan **{friendlyType}** akademik başarı şartı aranmaksızın devam eder."
                : $"Öğrenci normal öğrenim süresi (**{normalYears} yıl**) içindedir. **{friendlyType}** için ilgili yönergedeki özel şartların (GANO/rapor/belge) güncel olduğu teyit edilerek indirim uygulanır.");
        }
        else if (withinCapExtension)
        {
            verdict = "Koşullu";
            summary = $"Normal süre ({normalYears} yıl) dolmuş — ÇAP/Yandal ek süresi (+1 yıl) kapsamında kontrol gerekli";
            notes.Add($"Öğrenci normal öğrenim süresini (**{normalYears} yıl**) tamamlamış ancak **ÇAP/Yandal** kapsamında ek süre (en fazla +2 yarıyıl / +1 yıl) aralığındadır. Anadaldan mezuniyet durumu ve ÇAP/Burs Yönergesi birlikte teyit edilmelidir.");
        }
        else
        {
            verdict = "Uygun Değil";
            summary = $"Normal öğrenim süresi ({normalYears} yıl) aşılmış — Burs süresi sona ermiş";
            notes.Add($"Tamamlanan süre (**{completedProgramYears} yıl**), programın normal öğrenim süresini (**{normalYears} yıl**{(isCapOrYandal ? " + ÇAP ek süresi dahil" : "")}) aşmıştır. Normal süre aşımında dönem/kredi bazlı ücretlendirme uygulanır (Giriş yılı Burs Yönergesi ve Mütevelli Heyeti kararı teyit edilmelidir).");
        }

        if (prepYearsSpent > 1)
            notes.Add($"Uyarı: Hazırlık sınıfında **{prepYearsSpent} yıl** kalınması hâlinde 2. yıl hazırlık bursu giriş yılındaki FSMVÜ Burs Yönergesi kapsamında ayrıca kontrol edilmelidir.");
        if (isFrozenSemester)
            notes.Add("Not: Onaylı **kayıt dondurma (izinli)** dönemleri burs süresinden sayılmaz; öğrencinin dönüşünde bursu kaldığı yerden devam eder.");
        if (scholarshipType == "Engelli")
            notes.Add("Not: **Engelli İndirimi** için öğrencinin **giriş yılı**, **ÖSYM öncesi/sonrası sağlık kurulu engel oranı** ve ilgili yıl Mütevelli Heyeti / Burs Yönergesi kararı mutlaka teyit edilmelidir.");

        return new CalculatorResultDto
        {
            CalculatorName = "FSMVÜ Burs ve İndirim Devamlılık Simülatörü",
            VerdictBadge = verdict,
            SummaryTitle = summary,
            ExplanationMarkdown = string.Join("\n\n", notes),
            LegalBasis = "FSMVÜ Burs Yönergesi · Engelsiz FSMVÜ Yönergesi · ÇAP Yönergesi",
            Breakdown = new()
            {
                new("Burs / İndirim Türü", friendlyType),
                new("Normal Öğrenim Süresi", $"{normalYears} yıl (Tamamlanan: {completedProgramYears} yıl)"),
                new("Hazırlık / Kayıt Dondurma", $"Hazırlık: {prepYearsSpent} yıl · Dondurma: {(isFrozenSemester ? "Evet" : "Hayır")}"),
                new("ÇAP / Yandal & Disiplin", $"ÇAP/Yandal: {(isCapOrYandal ? "Evet" : "Hayır")} · Disiplin: {(hasDisciplinaryPenalty ? "Var" : "Yok")}")
            }
        };
    }

    /// <summary>
    /// 3) Yatay Geçiş (Kurum İçi / Kurumlararası GANO / Ek Madde-1 MYP) Ön Uygunluk Kontrolcüsü
    /// </summary>
    public CalculatorResultDto CalculateYatayGecisEligibility(
        string transferType,
        int currentSemester,
        int totalProgramSemesters,
        double gano4,
        double studentYksScore,
        double targetBaseScore,
        bool usedEkMadde1Before,
        bool hasDisciplinaryPenalty)
    {
        totalProgramSemesters = totalProgramSemesters is 4 or 8 or 10 or 12 ? totalProgramSemesters : 8;
        string friendlyType = transferType switch
        {
            "EkMadde1" => "Ek Madde-1 (Merkezi Yerleştirme Puanı)",
            "KurumIci" => "Kurum İçi Yatay Geçiş (GANO)",
            "Kurumlararasi" => "Kurumlararası Yatay Geçiş (GANO)",
            _ => transferType
        };

        var reasons = new List<string>();
        bool ok = true;

        if (hasDisciplinaryPenalty)
        {
            ok = false;
            reasons.Add("Disiplin cezası bulunan öğrencilerin yatay geçiş başvurusu mevzuat gereği reddedilir.");
        }

        if (transferType == "EkMadde1")
        {
            if (studentYksScore < 100 || studentYksScore > 600 || targetBaseScore < 100 || targetBaseScore > 600)
            {
                ok = false;
                reasons.Add("Lütfen **100 ile 600** arasında geçerli bir **Öğrenci YKS Yerleştirme Puanı** ve **Hedef Program Taban Puanı** girin.");
            }
            if (usedEkMadde1Before)
            {
                ok = false;
                reasons.Add("Ek Madde-1 (Merkezi Yerleştirme Puanı) ile yatay geçiş hakkı öğrenim hayatı boyunca **yalnızca bir kez** kullanılabilir (daha önce kullanılmışsa yalnızca önceki programa dönüş hakkı vardır).");
            }
            if (studentYksScore >= 100 && targetBaseScore >= 100 && studentYksScore <= 600 && targetBaseScore <= 600 && studentYksScore < targetBaseScore)
            {
                ok = false;
                reasons.Add($"Öğrencinin kayıt olduğu yıldaki merkezi yerleştirme puanı (**{studentYksScore.ToString("F2", TrCulture)}**), hedef programın aynı yıldaki taban puanından (**{targetBaseScore.ToString("F2", TrCulture)}**) düşük olduğu için Ek Madde-1 şartı sağlanmamaktadır.");
            }
            if (ok)
                reasons.Add($"Öğrencinin yerleştirme puanı (**{studentYksScore.ToString("F2", TrCulture)} ≥ {targetBaseScore.ToString("F2", TrCulture)}**) hedef programın kayıt yılı taban puanına eşit veya yüksek olduğundan **Ek Madde-1 ön şartı sağlanmaktadır** (hazırlık ve ara sınıflar dahil başvurulabilir; GANO şartı aranmaz).");
        }
        else
        {
            if (currentSemester < 1 || currentSemester > totalProgramSemesters)
            {
                ok = false;
                reasons.Add($"Mevcut yarıyıl değeri **1 ile {totalProgramSemesters}** arasında olmalıdır.");
            }
            else if (currentSemester <= 1)
            {
                ok = false;
                reasons.Add("Önlisans/lisans programlarının **hazırlık sınıfına, ilk yarıyılına ve son yarıyılına** GANO ile yatay geçiş yapılamaz.");
            }
            else if (currentSemester >= totalProgramSemesters)
            {
                ok = false;
                reasons.Add($"Programın **son yarıyılına** ({totalProgramSemesters}. yarıyıl) GANO ile yatay geçiş yapılamaz.");
            }
            if (gano4 < 0 || gano4 > 4.0)
            {
                ok = false;
                reasons.Add("GANO değeri **0,00 ile 4,00** arasında olmalıdır.");
            }
            else if (gano4 < 2.29)
            {
                ok = false;
                reasons.Add($"GANO (**{gano4.ToString("F2", TrCulture)} / 4,00**) YÖK Çerçeve Yönetmeliği genel başarı eşiğinin (100 üzerinden en az 60 / ~2,29) altındadır.");
            }
            if (ok)
                reasons.Add($"Yarıyıl (**{currentSemester}/{totalProgramSemesters}**) ve GANO (**{gano4.ToString("F2", TrCulture)} / 4,00**) ön şartları sağlanmaktadır. Kesin yerleştirme kontenjan, başarı sıralaması ve ilgili birim komisyon intibak kararıyla belirlenir.");
        }

        return new CalculatorResultDto
        {
            CalculatorName = "Yatay Geçiş / Ek Madde-1 Ön Uygunluk Kontrolcüsü",
            VerdictBadge = ok ? "Uygun" : "Uygun Değil",
            SummaryTitle = ok ? "Ön başvuru şartları sağlanıyor" : "Mevzuat ön şartı sağlanmıyor",
            ExplanationMarkdown = string.Join("\n\n", reasons.Select(r => $"- {r}")),
            LegalBasis = "YÖK Yükseköğretim Kurumlarında Geçiş Yönetmeliği (Ek Madde-1 dahil) · FSMVÜ Yatay Geçiş Yönergesi",
            Breakdown = new()
            {
                new("Geçiş Türü", friendlyType),
                new("Program Süresi / Yarıyıl", $"{totalProgramSemesters} yarıyıl · Mevcut: {currentSemester}. yarıyıl"),
                new("GANO / MYP Puanı", transferType == "EkMadde1"
                    ? $"Öğrenci: {studentYksScore.ToString("F2", TrCulture)} / Taban: {targetBaseScore.ToString("F2", TrCulture)}"
                    : $"GANO: {gano4.ToString("F2", TrCulture)} / 4,00"),
                new("Ön Karar", ok ? "Başvuru Alınabilir (Komisyon Değerlendirmesine Tabi)" : "Şart Sağlanmıyor")
            }
        };
    }

    /// <summary>
    /// 4) Resmî YÖK 4'lük ↔ 100'lük Not Dönüşüm Hesaplayıcısı
    /// Uses exact official YÖK table truncation (e.g. 3.00 -> 76.66, 2.00 -> 53.33, 3.99 -> 99.76, 4.00 -> 100.00).
    /// </summary>
    public CalculatorResultDto ConvertYokGrade(string direction, double value)
    {
        if (direction == "100to4")
        {
            if (double.IsNaN(value) || value < 30.0 || value > 100.0)
            {
                return new CalculatorResultDto
                {
                    CalculatorName = "Resmî YÖK 4'lük ↔ 100'lük Not Dönüşümü",
                    VerdictBadge = "Uygun Değil",
                    SummaryTitle = "Geçersiz aralık — 100'lük not 30,00 ile 100,00 arasında olmalıdır",
                    ExplanationMarkdown = "Resmî YÖK 4'lük ↔ 100'lük dönüşüm tablosu **30,00 (1,00)** ile **100,00 (4,00)** aralığında tanımlıdır. Lütfen bu aralıkta bir not girin.",
                    LegalBasis = "YÖK 4'lük Sistemdeki Notların 100'lük Sistemdeki Karşılıkları Tablosu"
                };
            }

            double gpa4 = Math.Round(1.0 + ((value - 30.0) / 70.0) * 3.0, 2, MidpointRounding.AwayFromZero);
            gpa4 = Math.Clamp(gpa4, 1.0, 4.0);

            return new CalculatorResultDto
            {
                CalculatorName = "Resmî YÖK 4'lük ↔ 100'lük Not Dönüşümü",
                VerdictBadge = "Bilgi",
                SummaryTitle = $"{value.ToString("F2", TrCulture)} / 100 → {gpa4.ToString("F2", TrCulture)} / 4,00",
                ExplanationMarkdown =
                    $"Resmî YÖK dönüşüm tablosu esasına göre **{value.ToString("F2", TrCulture)} / 100** notunun 4'lük sistemdeki karşılığı **{gpa4.ToString("F2", TrCulture)} / 4,00** olarak hesaplanır.\n\n" +
                    "*(Not: Üniversitenin kendi senato onaylı dönüşüm tablosu varsa öncelikle kurum tablosu, yoksa YÖK tablosu esas alınır.)*",
                LegalBasis = "YÖK 4'lük Sistemdeki Notların 100'lük Sistemdeki Karşılıkları Tablosu",
                Breakdown = new()
                {
                    new("Girilen 100'lük Not", value.ToString("F2", TrCulture)),
                    new("Resmî YÖK 4'lük Karşılığı", gpa4.ToString("F2", TrCulture))
                }
            };
        }
        else
        {
            if (double.IsNaN(value) || value < 1.0 || value > 4.0)
            {
                return new CalculatorResultDto
                {
                    CalculatorName = "Resmî YÖK 4'lük ↔ 100'lük Not Dönüşümü",
                    VerdictBadge = "Uygun Değil",
                    SummaryTitle = "Geçersiz aralık — 4'lük GANO 1,00 ile 4,00 arasında olmalıdır",
                    ExplanationMarkdown = "Resmî YÖK 4'lük → 100'lük dönüşüm tablosu **1,00 (30,00)** ile **4,00 (100,00)** aralığında tanımlıdır. *(100'lük bir not dönüştürmek için üstteki yönden '100'lük → 4'lük' seçin.)*",
                    LegalBasis = "YÖK 4'lük Sistemdeki Notların 100'lük Sistemdeki Karşılıkları Tablosu"
                };
            }

            // Official YÖK 4.00 -> 100.00 table uses 2-decimal truncation:
            // 1.00 = 30.00, 2.00 = 53.33, 3.00 = 76.66, 3.99 = 99.76, 4.00 = 100.00
            double exact = 30.0 + ((value - 1.0) / 3.0) * 70.0;
            double grade100 = value >= 4.0
                ? 100.00
                : Math.Floor((exact + 1e-9) * 100.0) / 100.0;

            return new CalculatorResultDto
            {
                CalculatorName = "Resmî YÖK 4'lük ↔ 100'lük Not Dönüşümü",
                VerdictBadge = "Bilgi",
                SummaryTitle = $"{value.ToString("F2", TrCulture)} / 4,00 → {grade100.ToString("F2", TrCulture)} / 100",
                ExplanationMarkdown =
                    $"Resmî YÖK dönüşüm tablosuna göre **{value.ToString("F2", TrCulture)} / 4,00** GANO değerinin 100'lük sistemdeki karşılığı **{grade100.ToString("F2", TrCulture)}** olarak hesaplanır.",
                LegalBasis = "YÖK 4'lük Sistemdeki Notların 100'lük Sistemdeki Karşılıkları Tablosu",
                Breakdown = new()
                {
                    new("Girilen 4'lük GANO", value.ToString("F2", TrCulture)),
                    new("Resmî YÖK 100'lük Karşılığı", grade100.ToString("F2", TrCulture))
                }
            };
        }
    }
}
