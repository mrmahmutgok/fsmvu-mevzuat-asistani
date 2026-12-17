/**
 * 7/24 Automated Öğrenci İşleri Direktörlüğü Internal Operational Calendar Deadline Alerter (runs daily at 08:30 Europe/Istanbul).
 * Creates Gmail reminder drafts (with ready-to-send EBYS cover letter text) 3 business days and 1 business day
 * before internal Student Affairs deadlines. NEVER sends emails automatically without human review.
 */

function checkCalendarDeadlinesDaily() {
  let calendar = null;
  try {
    calendar = readJsonFromSharedDrive(CONFIG.SYSTEM_JSON_FOLDER_ID, CONFIG.CALENDAR_FILE);
  } catch (err) {
    Logger.log('Calendar JSON read fallback: ' + err.message);
  }

  const events = (calendar && Array.isArray(calendar.events)) ? calendar.events : getFallbackInternalDeadlines();
  const today = stripTime(new Date());
  const props = PropertiesService.getScriptProperties();
  let draftsCreated = 0;
  const activeAlerts = [];

  for (let i = 0; i < events.length; i++) {
    const ev = events[i];
    if (!isInternalOperationalEvent(ev.title)) continue;
    if (!ev.start_date) continue;

    const targetDate = parseIsoDate(ev.start_date);
    if (!targetDate) continue;

    const businessDaysLeft = countBusinessDaysBetween(today, targetDate);
    if (businessDaysLeft >= 0 && businessDaysLeft <= 5) {
      activeAlerts.push({
        title: ev.title,
        displayDate: ev.display_date || ev.start_date,
        startDate: ev.start_date,
        period: ev.period || '2026-2027',
        businessDaysLeft: businessDaysLeft,
        ebysDraftText: buildEbysReminderTemplate(ev, businessDaysLeft)
      });
    }
    if (businessDaysLeft !== 3 && businessDaysLeft !== 1) continue;

    const alertKey = 'CAL_ALERT_' + ev.start_date + '_' + businessDaysLeft + '_' + sha256Hex(ev.title).substring(0, 8);
    if (props.getProperty(alertKey)) continue;

    const subject = '[Öğrenci İşleri Direktörlüğü Hatırlatma - ' + businessDaysLeft + ' İş Günü Kaldı] ' + ev.title;
    const body = buildEbysReminderTemplate(ev, businessDaysLeft);

    // Save strictly as Gmail Draft for human verification (zero automatic external send)
    GmailApp.createDraft('', subject, body);
    props.setProperty(alertKey, new Date().toISOString());
    draftsCreated++;
  }

  // Publish active internal alerts to Shared Drive so all 10 staff see them in their desktop app
  try {
    upsertJsonInSharedDrive(CONFIG.SYSTEM_JSON_FOLDER_ID, CONFIG.ACTIVE_ALERTS_FILE, {
      updatedAt: new Date().toISOString(),
      alerts: activeAlerts
    });
  } catch (err) {
    Logger.log('Active alerts publish failed: ' + err.message);
  }

  // Daily pruning of stale lock rows (older than 7 days)
  try {
    pruneStaleLocks();
  } catch (err) {
    Logger.log('Lock pruning warning: ' + err.message);
  }

  Logger.log('checkCalendarDeadlinesDaily finished: ' + draftsCreated + ' draft(s), ' + activeAlerts.length + ' shared alert(s).');
  return { draftsCreated: draftsCreated, sharedAlerts: activeAlerts.length };
}

function isInternalOperationalEvent(title) {
  const norm = normalizeTr(title);
  const internalKeywords = [
    'üst yazı',
    'öğrenci işleri direktörlüğü',
    '\u00f6idb',
    'öğrenci işlerine teslim',
    'imzalı sınav not',
    'sınav programlarının',
    'notların ilan edilip',
    'danışman ders kayıt onay',
    'komisyon',
    'yönetim kurulu',
    'kayıt listelerinin'
  ];
  for (let i = 0; i < internalKeywords.length; i++) {
    if (norm.indexOf(internalKeywords[i]) !== -1) return true;
  }
  return false;
}

function buildEbysReminderTemplate(ev, businessDaysLeft) {
  return [
    'T.C.',
    'FATİH SULTAN MEHMET VAKIF ÜNİVERSİTESİ',
    'ÖĞRENCİ İŞLERİ DİREKTÖRLÜĞÜNE',
    '',
    'Sayın Dekanlık / Enstitü / Yüksekokul Müdürlükleri,',
    '',
    '2026-2027 Eğitim-Öğretim Yılı Akademik Takvimi uyarınca aşağıda belirtilen iç işlem süresine ' + businessDaysLeft + ' iş günü kalmıştır:',
    '',
    '• İşlem: ' + ev.title,
    '• Takvim Tarihi: ' + (ev.display_date || ev.start_date),
    '• Dönem: ' + (ev.period || '2026-2027'),
    '',
    'Sürecin akademik takvimde ilan edilen tarihlere uygun olarak tamamlanması ve ilgili evrakın EBYS üzerinden Öğrenci İşleri Direktörlüğüne iletilmesi hususunda gereğini arz/rica ederiz.',
    '',
    '---',
    'Not: Bu taslak FSMVÜ Öğrenci İşleri Direktörlüğü 7/24 Akademik Takvim Takip Botu tarafından otomatik hazırlanmıştır. Alıcı listesini ekleyip kontrol ettikten sonra gönderebilirsiniz.'
  ].join('\n');
}

function parseIsoDate(iso) {
  const m = String(iso || '').match(/^(\d{4})-(\d{2})-(\d{2})/);
  if (!m) return null;
  return new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]));
}

function stripTime(d) {
  return new Date(d.getFullYear(), d.getMonth(), d.getDate());
}

const OFFICIAL_HOLIDAYS = {
  '2026-08-30': true, '2026-10-29': true,
  '2027-01-01': true, '2027-03-09': true, '2027-03-10': true, '2027-03-11': true,
  '2027-04-23': true, '2027-05-01': true, '2027-05-16': true, '2027-05-17': true,
  '2027-05-18': true, '2027-05-19': true, '2027-07-15': true, '2027-08-30': true
};

function formatIsoDateLocal(d) {
  const y = d.getFullYear();
  const m = ('0' + (d.getMonth() + 1)).slice(-2);
  const day = ('0' + d.getDate()).slice(-2);
  return y + '-' + m + '-' + day;
}

function countBusinessDaysBetween(start, end) {
  if (end < start) return -1;
  if (end.getTime() === start.getTime()) return 0;
  let count = 0;
  const cursor = new Date(start.getTime());
  while (cursor < end) {
    cursor.setDate(cursor.getDate() + 1);
    const day = cursor.getDay();
    if (day !== 0 && day !== 6 && !OFFICIAL_HOLIDAYS[formatIsoDateLocal(cursor)]) count++;
  }
  return count;
}

function getFallbackInternalDeadlines() {
  return [
    {
      period: 'Güz Yarıyılı',
      display_date: '28 Aralık 2026',
      start_date: '2026-12-28',
      title: 'Bütünleme Sınav Programlarının Belirlenmesi ve İlan Edilmek Üzere Üst Yazı ile Öğrenci İşleri Direktörlüğüne Gönderilmesi'
    },
    {
      period: 'Güz Yarıyılı',
      display_date: '30 Aralık 2026',
      start_date: '2026-12-30',
      title: 'Dönem Sonu (Final) Notlarının İlan Edilip Sonuçlandırılması İçin Son Gün'
    },
    {
      period: 'Bahar Yarıyılı',
      display_date: '3 Şubat 2027',
      start_date: '2027-02-03',
      title: 'Güz Yarıyılı Derslerine Ait İmzalı Sınav Not Listelerinin Öğrenci İşlerine Teslim Edilmesi'
    }
  ];
}
