/**
 * Main Web App Entrypoint & Trigger Installer for FSMVÜ Öğrenci İşleri Direktörlüğü 7/24 Cloud Backend.
 * Deployed with access: DOMAIN (@fsm.edu.tr only).
 */

function doGet(e) {
  try {
    const action = (e && e.parameter && e.parameter.action) ? String(e.parameter.action) : 'health';

    if (action === 'health') {
      return jsonResponse({
        ok: true,
        service: 'FSMVÜ Öğrenci İşleri Direktörlüğü 7/24 Bulut Arka Ucu',
        version: '1.0.0',
        serverTime: new Date().toISOString()
      });
    }

    if (action === 'locks') {
      return jsonResponse({ ok: true, locks: listActiveLocks() });
    }

    if (action === 'announcements') {
      const data = readJsonFromSharedDrive(CONFIG.SYSTEM_JSON_FOLDER_ID, CONFIG.ANNOUNCEMENTS_FILE);
      return jsonResponse({ ok: true, data: data || { lastSyncAt: '', items: [] } });
    }

    return jsonResponse({ ok: false, error: 'Bilinmeyen action: ' + action });
  } catch (err) {
    return jsonResponse({ ok: false, error: err.message });
  }
}

function doPost(e) {
  try {
    const body = e && e.postData && e.postData.contents ? JSON.parse(e.postData.contents) : {};
    const action = String(body.action || '');

    if (action === 'acquire' || action === 'drafted' || action === 'release') {
      const statusMap = { acquire: 'LOCKED', drafted: 'DRAFTED', release: 'RELEASED' };
      const res = upsertThreadLock(
        body.threadIdHash,
        statusMap[action],
        body.staffName,
        body.staffEmail
      );
      return jsonResponse(res);
    }

    if (action === 'refreshAnnouncements') {
      const data = cronEvery15Minutes();
      const count = (data && Array.isArray(data.items)) ? data.items.length : 0;
      const lastSync = (data && data.lastSyncAt) ? data.lastSyncAt : '';
      return jsonResponse({ ok: true, count: count, lastSyncAt: lastSync });
    }

    return jsonResponse({ ok: false, error: 'Desteklenmeyen POST action: ' + action });
  } catch (err) {
    return jsonResponse({ ok: false, error: err.message });
  }
}

function jsonResponse(obj) {
  return ContentService
    .createTextOutput(JSON.stringify(obj))
    .setMimeType(ContentService.MimeType.JSON);
}

/**
 * Run ONCE manually from Apps Script Editor to activate 7/24 triggers (runs even when all PCs are off).
 */
function setupTriggers() {
  const existing = ScriptApp.getProjectTriggers();
  for (let i = 0; i < existing.length; i++) {
    ScriptApp.deleteTrigger(existing[i]);
  }

  // 1) Scrape FSMVÜ + YÖK + Resmî Gazete every 15 minutes
  ScriptApp.newTrigger('cronEvery15Minutes')
    .timeBased()
    .everyMinutes(15)
    .create();

  // 2) Check internal Öğrenci İşleri Direktörlüğü calendar deadlines every weekday morning at 08:30
  ScriptApp.newTrigger('checkCalendarDeadlinesDaily')
    .timeBased()
    .atHour(8)
    .nearMinute(30)
    .everyDays(1)
    .create();

  // Run initial scrape immediately to seed guncel_duyurular.json and manifest.json
  const result = cronEvery15Minutes();
  const count = (result && Array.isArray(result.items)) ? result.items.length : 0;
  Logger.log('7/24 zamanlayıcılar başarıyla kuruldu. İlk tarama: ' + count + ' duyuru.');
}
