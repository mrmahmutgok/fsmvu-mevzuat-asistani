/**
 * Zero-PII 10-Staff Email Collision Lock Service backed by Google Sheets (03_Eposta_Kilit_Tablosu).
 * Stores ONLY: thread_id_hash (SHA-256), status (LOCKED | DRAFTED | RELEASED), staff_name, staff_email, updated_at, expires_at.
 * NEVER stores student names, student emails, subjects, or email bodies!
 */

function getOrInitLockSheet() {
  const ss = SpreadsheetApp.openById(CONFIG.LOCK_SHEET_ID);
  let sheet = ss.getSheetByName(CONFIG.LOCK_SHEET_NAME);
  if (!sheet) {
    sheet = ss.getSheets()[0];
    sheet.setName(CONFIG.LOCK_SHEET_NAME);
  }
  if (sheet.getLastRow() === 0) {
    sheet.appendRow(['thread_id_hash', 'status', 'staff_name', 'staff_email', 'updated_at', 'expires_at']);
    sheet.setFrozenRows(1);
  }
  return sheet;
}

function sanitizeSheetCell(val) {
  const s = String(val || '').trim();
  if (/^[=+\-@\t\r]/.test(s)) return "'" + s;
  return s;
}

function listActiveLocks() {
  const sheet = getOrInitLockSheet();
  const rows = sheet.getDataRange().getValues();
  const nowMs = Date.now();
  const sevenDaysMs = 7 * 24 * 60 * 60 * 1000;
  const active = {};

  for (let i = 1; i < rows.length; i++) {
    const hash = String(rows[i][0] || '').trim();
    const status = String(rows[i][1] || '').trim();
    const staffName = String(rows[i][2] || '').trim();
    const staffEmail = String(rows[i][3] || '').trim();
    const updatedAt = String(rows[i][4] || '').trim();
    const expiresAt = String(rows[i][5] || '').trim();

    if (!hash || status === 'RELEASED') continue;
    if (status === 'LOCKED' && expiresAt) {
      const expMs = Date.parse(expiresAt);
      if (!isNaN(expMs) && expMs < nowMs) continue;
    }
    if (status === 'DRAFTED' && updatedAt) {
      const updMs = Date.parse(updatedAt);
      if (!isNaN(updMs) && (nowMs - updMs) > sevenDaysMs) continue;
    }

    active[hash] = {
      threadIdHash: hash,
      status: status,
      staffName: staffName,
      staffEmail: staffEmail,
      updatedAt: updatedAt,
      expiresAt: expiresAt
    };
  }
  return active;
}

function pruneStaleLocks() {
  const scriptLock = LockService.getScriptLock();
  scriptLock.waitLock(10000);
  try {
    const sheet = getOrInitLockSheet();
    const rows = sheet.getDataRange().getValues();
    const nowMs = Date.now();
    const sevenDaysMs = 7 * 24 * 60 * 60 * 1000;
    for (let i = rows.length - 1; i >= 1; i--) {
      const status = String(rows[i][1] || '').trim();
      const updatedMs = Date.parse(String(rows[i][4] || ''));
      const expMs = Date.parse(String(rows[i][5] || ''));
      const expiredLock = status === 'LOCKED' && !isNaN(expMs) && (nowMs - expMs) > 24 * 60 * 60 * 1000;
      const oldRow = !isNaN(updatedMs) && (nowMs - updatedMs) > sevenDaysMs;
      if (status === 'RELEASED' || expiredLock || oldRow) {
        sheet.deleteRow(i + 1);
      }
    }
  } finally {
    scriptLock.releaseLock();
  }
}

function upsertThreadLock(threadIdHash, status, staffName, staffEmail) {
  if (!threadIdHash || !/^[a-f0-9]{16,64}$/i.test(threadIdHash)) {
    throw new Error('Geçersiz thread_id_hash (yalnızca SHA-256 hex kabul edilir).');
  }
  const safeStatus = (status === 'DRAFTED' || status === 'RELEASED') ? status : 'LOCKED';
  const safeName = sanitizeSheetCell(String(staffName || 'Öğrenci İşleri Personeli').substring(0, 60));
  const safeEmail = sanitizeSheetCell(String(staffEmail || '').toLowerCase().trim());

  if (!safeEmail || !safeEmail.endsWith('@' + CONFIG.CORPORATE_DOMAIN)) {
    throw new Error('Yalnızca @' + CONFIG.CORPORATE_DOMAIN + ' kurumsal hesapları kilit işlemi yapabilir.');
  }

  const scriptLock = LockService.getScriptLock();
  scriptLock.waitLock(10000);
  try {
    const sheet = getOrInitLockSheet();
    const data = sheet.getDataRange().getValues();
    const now = new Date();
    const expires = new Date(now.getTime() + CONFIG.LOCK_TTL_MINUTES * 60 * 1000);
    const nowIso = now.toISOString();
    const expIso = safeStatus === 'LOCKED' ? expires.toISOString() : '';

    let foundRow = -1;
    for (let i = 1; i < data.length; i++) {
      if (String(data[i][0]).trim() === threadIdHash) {
        foundRow = i + 1;
        // Prevent hijacking another staff member's active unexpired LOCKED thread
        const existingStatus = String(data[i][1]);
        const existingEmail = String(data[i][3]).toLowerCase();
        const existingExp = Date.parse(String(data[i][5] || ''));
        if (
          safeStatus === 'LOCKED' &&
          existingStatus === 'LOCKED' &&
          existingEmail &&
          existingEmail !== safeEmail &&
          !isNaN(existingExp) &&
          existingExp > now.getTime()
        ) {
          return {
            ok: false,
            conflict: true,
            lockedByName: String(data[i][2]),
            lockedByEmail: existingEmail,
            expiresAt: String(data[i][5])
          };
        }
        break;
      }
    }

    const rowValues = [threadIdHash, safeStatus, safeName, safeEmail, nowIso, expIso];
    if (foundRow > 0) {
      sheet.getRange(foundRow, 1, 1, 6).setValues([rowValues]);
    } else {
      sheet.appendRow(rowValues);
    }

    return {
      ok: true,
      conflict: false,
      threadIdHash: threadIdHash,
      status: safeStatus,
      staffName: safeName,
      staffEmail: safeEmail,
      updatedAt: nowIso,
      expiresAt: expIso
    };
  } finally {
    scriptLock.releaseLock();
  }
}
