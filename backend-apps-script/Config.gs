/**
 * FSMVÜ Öğrenci İşleri Direktörlüğü — 7/24 Bulut Arka Ucu Yapılandırması
 * Geliştirme: Mahmut GÖK — Öğrenci İşleri Büro Görevlisi (Dijitalleştirme ve Teknoloji Süreçleri)
 *
 * NOT: Bu dosyada ASLA API anahtarı, OAuth secret veya öğrenci kişisel verisi yer almaz.
 * Yalnızca @fsm.edu.tr Ortak Drive yapısal klasör/tablo kimlikleri tanımlıdır.
 */

const CONFIG = Object.freeze({
  CORPORATE_DOMAIN: 'fsm.edu.tr',
  SHARED_DRIVE_ID: '0AB0IPOKxKwQfUk9PVA',
  MEVZUAT_FOLDER_ID: '1XABe_u6vSaLwRFKr3efKIkcTlrIaQB-q',
  SYSTEM_JSON_FOLDER_ID: '12pZtmHPs1lUAZthVVP_8s4rznsznrEAY',
  LOCK_SHEET_ID: '1UPyAeNuUJsj0T4GvTSBFclxzTnQYHZiqJF0-sMcyYAg',
  LOCK_SHEET_NAME: 'EpostaKilitleri',
  LOCK_TTL_MINUTES: 30,

  ANNOUNCEMENTS_FILE: 'guncel_duyurular.json',
  MANIFEST_FILE: 'manifest.json',
  CALENDAR_FILE: 'takvim_2026_2027.json',
  ACTIVE_ALERTS_FILE: 'aktif_takvim_uyarilari.json',

  // Strict Higher-Education & Student Affairs whitelist for Resmî Gazete, YÖK & FSMVÜ General
  // Note: generic 'fsmvü' / university name removed so publisher/HR/tender notices never slip through
  HIGHER_ED_WHITELIST: [
    '2547',
    'yükseköğretim',
    'öğrenci',
    'önlisans',
    'ön lisans',
    'lisansüstü',
    'yatay geçiş',
    'dikey geçiş',
    'dgs',
    'yks',
    'ösym',
    'burs',
    'kayıt dondurma',
    'ders kayıt',
    'kayıt yenileme',
    'azami süre',
    'askeralma',
    'diploma',
    'mezuniyet',
    'çift anadal',
    'yandal',
    'yaz okulu',
    'yaz öğretimi',
    'akademik takvim',
    'bütünleme',
    'final sınav',
    'sınav takvim',
    'mazeret sınav',
    'tek ders',
    'ek sınav',
    'ek yerleştirme',
    'özel yetenek',
    'vakıf yükseköğretim',
    'yabancı uyruklu öğrenci',
    'uluslararası öğrenci',
    'muafiyet',
    'intibak',
    'staj yönergesi',
    'disiplin yönetmeliği'
  ],

  // Strict noise blacklist (prevents agricultural, customs, IT recruitment, publisher, patent & diplomacy clutter)
  NOISE_BLACKLIST: [
    'tarım ürünleri',
    'lisanslı depoculuk',
    'gümrük',
    'ithalat',
    'ihracat',
    'vergi usul',
    'sözleşmeli bilişim personeli',
    'sözleşmeli personel alım',
    'öğretim elemanı alım',
    'öğretim üyesi alım',
    'personel alım ilanı',
    'sözlü sınav tarihleri',
    'büyükelçiliği',
    'uruguay',
    'azerbaycan',
    'tunus',
    'mısır hükümeti',
    'nizami gencevi',
    'arapça hat sanatı',
    'ibero-amerikan',
    'güneyde sürdürülebilir',
    'türk patent',
    'stratejik plan',
    'organizasyon şeması',
    'ihale ilanı',
    'doğrudan temin',
    'milli emlak',
    'enerji piyasası',
    'bankacılık düzenleme',
    'sermaye piyasası',
    'tanınmış uluslararası yayınevi',
    'yayınevi beyanı',
    'akademik teşvik',
    'doçentlik başvuru',
    'radyoaktif atık'
  ]
});

/**
 * Normalizes Turkish text for reliable case-insensitive whitelist/blacklist matching.
 */
function normalizeTr(text) {
  return String(text || '')
    .replace(/İ/g, 'i')
    .replace(/I/g, 'ı')
    .toLowerCase()
    .replace(/\s+/g, ' ')
    .trim();
}

/**
 * Returns true if an external announcement/gazette record is relevant to Student Affairs (Öğrenci İşleri Direktörlüğü).
 */
function isHigherEdRelevant(title, summary, sourceBoard) {
  const hay = normalizeTr(title + ' ' + summary);
  if (!hay) return false;

  // Reject explicit noise across all external sources (and recruitment notices on FSMVÜ General)
  for (let i = 0; i < CONFIG.NOISE_BLACKLIST.length; i++) {
    if (hay.indexOf(CONFIG.NOISE_BLACKLIST[i]) !== -1) {
      return false;
    }
  }

  // FSMVÜ Student Affairs board is always relevant unless explicitly blacklisted
  if (sourceBoard === 'Öğrenci İşleri') {
    return true;
  }

  // Resmî Gazete, YÖK and FSMVÜ General must match at least one Student Affairs whitelist keyword
  for (let i = 0; i < CONFIG.HIGHER_ED_WHITELIST.length; i++) {
    if (hay.indexOf(CONFIG.HIGHER_ED_WHITELIST[i]) !== -1) {
      return true;
    }
  }

  return false;
}

/**
 * Updates an existing JSON file IN-PLACE on the exact same fileId in Shared Drive (zero trash buildup,
 * stable fileId), creating it ONLY on first run. Uses Drive Advanced Service v3 with supportsAllDrives: true.
 */
function upsertJsonInSharedDrive(folderId, fileName, payloadObj) {
  const scriptLock = LockService.getScriptLock();
  scriptLock.waitLock(15000);
  try {
    const escapedName = String(fileName).replace(/'/g, "\\'");
    const query = "'" + folderId + "' in parents and name = '" + escapedName + "' and trashed = false";
    const listRes = Drive.Files.list({
      q: query,
      fields: 'files(id, name, modifiedTime)',
      supportsAllDrives: true,
      includeItemsFromAllDrives: true,
      corpora: 'allDrives',
      pageSize: 5
    });

    const jsonText = JSON.stringify(payloadObj, null, 2);
    const blob = Utilities.newBlob(jsonText, 'application/json', fileName);

    if (listRes && listRes.files && listRes.files.length > 0) {
      const existingId = listRes.files[0].id;
      Drive.Files.update({}, existingId, blob, { supportsAllDrives: true });
      return { fileId: existingId, action: 'updated', bytes: jsonText.length };
    }

    const created = Drive.Files.create(
      {
        name: fileName,
        parents: [folderId],
        mimeType: 'application/json'
      },
      blob,
      { supportsAllDrives: true }
    );
    return { fileId: created.id, action: 'created', bytes: jsonText.length };
  } finally {
    scriptLock.releaseLock();
  }
}

/**
 * Reads a JSON file from Shared Drive by filename (returns null if missing).
 */
function readJsonFromSharedDrive(folderId, fileName) {
  const escapedName = String(fileName).replace(/'/g, "\\'");
  const query = "'" + folderId + "' in parents and name = '" + escapedName + "' and trashed = false";
  const listRes = Drive.Files.list({
    q: query,
    fields: 'files(id, name)',
    supportsAllDrives: true,
    includeItemsFromAllDrives: true,
    corpora: 'allDrives',
    pageSize: 1
  });

  if (!listRes || !listRes.files || listRes.files.length === 0) {
    return null;
  }

  const fileId = listRes.files[0].id;
  const content = DriveApp.getFileById(fileId).getBlob().getDataAsString('UTF-8');
  return JSON.parse(content);
}

/**
 * Computes hex SHA-256 hash using built-in Utilities.
 */
function sha256Hex(input) {
  const bytes = Utilities.computeDigest(Utilities.DigestAlgorithm.SHA_256, String(input || ''), Utilities.Charset.UTF_8);
  return bytes
    .map(function (b) {
      const v = b < 0 ? b + 256 : b;
      return ('0' + v.toString(16)).slice(-2);
    })
    .join('');
}
