/**
 * 7/24 Automated Higher-Education & FSMVÜ Announcement Scraper (runs on Google servers every 15 minutes).
 * Fixed live URLs (ogrenci.fsm.edu.tr/, www.fsm.edu.tr/, yok.gov.tr/tr/announcements, resmigazete.gov.tr/),
 * fetches detail page summaries + PDF links, preserves existing Shared Drive file on transient network outages,
 * and writes guncel_duyurular.json + manifest.json IN-PLACE in Shared Drive 02_Sistem_JSON.
 */

function cronEvery15Minutes() {
  const collected = [];
  const errors = [];

  try {
    collected.push.apply(collected, scrapeFsmvuBoard('https://ogrenci.fsm.edu.tr/', 'Öğrenci İşleri', 14));
  } catch (err) {
    errors.push('ogrenci.fsm.edu.tr: ' + err.message);
  }

  try {
    collected.push.apply(collected, scrapeFsmvuBoard('https://www.fsm.edu.tr/', 'FSMVÜ Genel', 8));
  } catch (err) {
    errors.push('fsm.edu.tr: ' + err.message);
  }

  try {
    collected.push.apply(collected, scrapeYokAnnouncements(10));
  } catch (err) {
    errors.push('yok.gov.tr: ' + err.message);
  }

  try {
    collected.push.apply(collected, scrapeResmiGazeteToday(10));
  } catch (err) {
    errors.push('resmigazete.gov.tr: ' + err.message);
  }

  // Deduplicate by normalized URL and filter strictly
  const seen = {};
  const filtered = [];
  for (let i = 0; i < collected.length; i++) {
    const item = collected[i];
    const key = String(item.url || item.title).toLowerCase().replace(/\/+$/, '').trim();
    if (!key || seen[key]) continue;
    if (!isHigherEdRelevant(item.title, item.summary, item.sourceBoard)) continue;
    seen[key] = true;
    filtered.push(item);
  }

  // Guard: never wipe existing Shared Drive announcements with an empty array on transient outages
  if (filtered.length === 0) {
    Logger.log('cronEvery15Minutes aborted overwrite: 0 items collected. Errors: ' + errors.join(' | '));
    return { skippedOverwrite: true, errors: errors };
  }

  // Sort: newest DateIso first, FSMVÜ Öğrenci İşleri prioritized on equal dates
  filtered.sort(function (a, b) {
    const da = String(a.dateIso || '0000-00-00');
    const db = String(b.dateIso || '0000-00-00');
    if (da !== db) return db.localeCompare(da);
    const pa = a.sourceBoard === 'Öğrenci İşleri' ? 0 : (a.sourceBoard === 'FSMVÜ Genel' ? 1 : 2);
    const pb = b.sourceBoard === 'Öğrenci İşleri' ? 0 : (b.sourceBoard === 'FSMVÜ Genel' ? 1 : 2);
    return pa - pb;
  });

  const nowIso = new Date().toISOString();
  const payload = {
    lastSyncAt: nowIso,
    totalCount: filtered.length,
    errors: errors,
    items: filtered.slice(0, 40)
  };

  const annResult = upsertJsonInSharedDrive(CONFIG.SYSTEM_JSON_FOLDER_ID, CONFIG.ANNOUNCEMENTS_FILE, payload);

  const manifest = {
    schemaVersion: '1.0.0',
    updatedAt: nowIso,
    updatedBy: 'FSMVÜ Öğrenci İşleri Direktörlüğü 7/24 Bulut Botu',
    announcementsCount: payload.items.length,
    announcementsHash: sha256Hex(JSON.stringify(payload.items)),
    announcementsFileId: annResult.fileId,
    mevzuatFolderId: CONFIG.MEVZUAT_FOLDER_ID,
    systemJsonFolderId: CONFIG.SYSTEM_JSON_FOLDER_ID
  };
  upsertJsonInSharedDrive(CONFIG.SYSTEM_JSON_FOLDER_ID, CONFIG.MANIFEST_FILE, manifest);

  Logger.log('cronEvery15Minutes completed: ' + payload.items.length + ' items saved (' + annResult.action + ').');
  return payload;
}

function scrapeFsmvuBoard(boardUrl, sourceBoard, maxItems) {
  const resp = UrlFetchApp.fetch(boardUrl, {
    muteHttpExceptions: true,
    followRedirects: true,
    headers: { 'User-Agent': 'FSMVU-OgrenciIsleri-MevzuatBot/1.0' }
  });
  const code = resp.getResponseCode();
  if (code !== 200) {
    throw new Error('HTTP ' + code + ' on ' + boardUrl);
  }

  const html = resp.getContentText('UTF-8');
  const origin = boardUrl.indexOf('ogrenci.fsm.edu.tr') !== -1
    ? 'https://ogrenci.fsm.edu.tr'
    : 'https://www.fsm.edu.tr';

  const items = [];
  const linkRegex = /<a[^>]+href=["'](\/duyuru\/[^"'#?]+|https?:\/\/(?:ogrenci|www)\.fsm\.edu\.tr\/duyuru\/[^"'#?]+)["'][^>]*>([\s\S]*?)<\/a>/gi;
  let match;
  const seen = {};

  while ((match = linkRegex.exec(html)) !== null && items.length < maxItems) {
    let url = match[1].trim();
    if (url.indexOf('/') === 0) url = origin + url;
    const normUrl = url.toLowerCase().replace(/\/+$/, '');
    if (seen[normUrl]) continue;

    const rawText = stripHtmlTags(match[2]);
    const cleanTitle = cleanFsmvuTitle(rawText);
    if (cleanTitle.length < 8) continue;

    seen[normUrl] = true;
    const dateInfo = extractTurkishDate(rawText + ' ' + url);
    let summary = cleanTitle;
    let content = cleanTitle;
    let pdfUrls = [];

    // Enrich top 8 items with detail page text & PDF attachment links (within Apps Script execution budget)
    if (items.length < 8) {
      try {
        const dResp = UrlFetchApp.fetch(url, {
          muteHttpExceptions: true,
          followRedirects: true,
          headers: { 'User-Agent': 'FSMVU-OgrenciIsleri-MevzuatBot/1.0' }
        });
        if (dResp.getResponseCode() === 200) {
          const dHtml = dResp.getContentText('UTF-8');
          const contentMatch = dHtml.match(/class=["'][^"']*fsm-page-news-content[^"']*["'][^>]*>([\s\S]{0,25000})/i);
          if (contentMatch) {
            let block = contentMatch[1];
            const navIdx = block.toLowerCase().indexOf('fsm-page-news-navigation');
            if (navIdx > 0) block = block.substring(0, navIdx);
            const plain = stripHtmlTags(block);
            if (plain.length > 20) {
              content = plain.substring(0, 4000);
              summary = plain.length > 210 ? plain.substring(0, 210).replace(/\s+\S*$/, '') + '…' : plain;
            }
            const pdfRe = /href=["']([^"']+\.pdf[^"']*)["']/gi;
            let pm;
            const seenPdf = {};
            while ((pm = pdfRe.exec(block)) !== null) {
              let pu = pm[1].trim();
              if (pu.indexOf('http') !== 0) pu = origin + (pu.indexOf('/') === 0 ? pu : '/' + pu);
              if (!seenPdf[pu]) {
                seenPdf[pu] = true;
                pdfUrls.push(pu);
              }
            }
          }
        }
      } catch (e) {
        // Keep fallback title summary if single detail page times out
      }
    }

    items.push({
      id: 'fsm_' + sha256Hex(url).substring(0, 12),
      title: cleanTitle,
      dateDisplay: dateInfo.display,
      dateIso: dateInfo.iso,
      sourceBoard: sourceBoard,
      category: sourceBoard === 'Öğrenci İşleri' ? 'Öğrenci İşleri Direktörlüğü' : 'FSMVÜ Resmî Duyuru',
      url: url,
      summary: summary,
      content: content,
      attachmentPdfUrls: pdfUrls,
      fetchedAt: new Date().toISOString()
    });
  }

  return items;
}

function scrapeYokAnnouncements(maxItems) {
  const yokUrl = 'https://www.yok.gov.tr/tr/announcements';
  const resp = UrlFetchApp.fetch(yokUrl, {
    muteHttpExceptions: true,
    followRedirects: true,
    headers: { 'User-Agent': 'FSMVU-OgrenciIsleri-MevzuatBot/1.0' }
  });
  const code = resp.getResponseCode();
  if (code !== 200) {
    throw new Error('HTTP ' + code + ' on ' + yokUrl);
  }

  const html = resp.getContentText('UTF-8');
  const items = [];
  const linkRegex = /<a[^>]+href=["']([^"']*\/tr\/announcements\/[^"'?#]+)["'][^>]*>([\s\S]*?)<\/a>/gi;
  let match;
  const seen = {};

  while ((match = linkRegex.exec(html)) !== null && items.length < maxItems * 3) {
    let url = match[1].trim();
    if (url.indexOf('http') !== 0) url = 'https://www.yok.gov.tr' + (url.indexOf('/') === 0 ? url : '/' + url);
    const normUrl = url.toLowerCase().replace(/\/+$/, '');
    if (seen[normUrl]) continue;
    const title = stripHtmlTags(match[2]);
    if (title.length < 15 || title.length > 260) continue;
    if (!isHigherEdRelevant(title, '', 'YÖK')) continue;

    seen[normUrl] = true;
    const dateInfo = extractTurkishDate(title);
    items.push({
      id: 'yok_' + sha256Hex(url).substring(0, 12),
      title: title,
      dateDisplay: dateInfo.display || Utilities.formatDate(new Date(), 'Europe/Istanbul', 'dd.MM.yyyy'),
      dateIso: dateInfo.iso || Utilities.formatDate(new Date(), 'Europe/Istanbul', 'yyyy-MM-dd'),
      sourceBoard: 'YÖK',
      category: 'YÖK Resmî Duyurusu',
      url: url,
      summary: 'YÖK Resmî Duyurusu — ' + title,
      content: title + '\nKaynak: ' + url,
      attachmentPdfUrls: [],
      fetchedAt: new Date().toISOString()
    });
    if (items.length >= maxItems) break;
  }

  return items;
}

function scrapeResmiGazeteToday(maxItems) {
  const resp = UrlFetchApp.fetch('https://www.resmigazete.gov.tr/', {
    muteHttpExceptions: true,
    followRedirects: true,
    headers: { 'User-Agent': 'FSMVU-OgrenciIsleri-MevzuatBot/1.0' }
  });
  const code = resp.getResponseCode();
  if (code !== 200) {
    throw new Error('HTTP ' + code + ' on resmigazete.gov.tr');
  }

  const html = resp.getContentText('UTF-8');
  const todayIso = Utilities.formatDate(new Date(), 'Europe/Istanbul', 'yyyy-MM-dd');
  const todayDisplay = Utilities.formatDate(new Date(), 'Europe/Istanbul', 'dd.MM.yyyy');
  const items = [];
  const linkRegex = /<a[^>]+href=["'](https?:\/\/www\.resmigazete\.gov\.tr\/eskiler\/[^"']+|\/eskiler\/[^"']+)["'][^>]*>([\s\S]*?)<\/a>/gi;
  let match;
  const seen = {};

  while ((match = linkRegex.exec(html)) !== null && items.length < maxItems) {
    let url = match[1].trim();
    if (url.indexOf('/') === 0) url = 'https://www.resmigazete.gov.tr' + url;
    if (seen[url]) continue;
    const title = stripHtmlTags(match[2]);
    if (title.length < 18) continue;
    if (!isHigherEdRelevant(title, '', 'Resmî Gazete')) continue;

    seen[url] = true;
    items.push({
      id: 'rg_' + sha256Hex(url).substring(0, 12),
      title: title,
      dateDisplay: todayDisplay,
      dateIso: todayIso,
      sourceBoard: 'Resmî Gazete',
      category: 'Resmî Gazete (Yükseköğretim)',
      url: url,
      summary: 'Resmî Gazete (' + todayDisplay + ') — ' + title,
      content: title,
      attachmentPdfUrls: url.toLowerCase().indexOf('.pdf') !== -1 ? [url] : [],
      fetchedAt: new Date().toISOString()
    });
  }

  return items;
}

function decodeHtmlEntities(str) {
  let out = String(str || '');
  const named = {
    '&nbsp;': ' ', '&amp;': '&', '&quot;': '"', '&#39;': "'", '&apos;': "'",
    '&lt;': '<', '&gt;': '>', '&rsquo;': '’', '&lsquo;': '‘', '&rdquo;': '”', '&ldquo;': '“',
    '&ndash;': '–', '&mdash;': '—', '&hellip;': '…', '&bull;': '•', '&middot;': '·',
    '&ouml;': 'ö', '&Ouml;': 'Ö', '&uuml;': 'ü', '&Uuml;': 'Ü',
    '&ccedil;': 'ç', '&Ccedil;': 'Ç', '&scedil;': 'ş', '&Scedil;': 'Ş',
    '&gbreve;': 'ğ', '&Gbreve;': 'Ğ', '&idot;': 'ı', '&Idot;': 'İ',
    '&acirc;': 'â', '&Acirc;': 'Â', '&icirc;': 'î', '&Icirc;': 'Î',
    '&ucirc;': 'û', '&Ucirc;': 'Û', '&euro;': '€', '&copy;': '©', '&reg;': '®'
  };
  for (let pass = 0; pass < 3; pass++) {
    const prev = out;
    out = out.replace(/&#x([0-9a-fA-F]+);/g, function (_, hex) {
      const cp = parseInt(hex, 16);
      return isNaN(cp) ? '' : String.fromCodePoint(cp);
    });
    out = out.replace(/&#(\d+);/g, function (_, dec) {
      const cp = parseInt(dec, 10);
      return isNaN(cp) ? '' : String.fromCodePoint(cp);
    });
    out = out.replace(/&[a-zA-Z]+;/g, function (ent) {
      return Object.prototype.hasOwnProperty.call(named, ent) ? named[ent] : ent;
    });
    if (out === prev) break;
  }
  return out;
}

function stripHtmlTags(html) {
  const cleaned = String(html || '')
    .replace(/<script[\s\S]*?<\/script>/gi, ' ')
    .replace(/<style[\s\S]*?<\/style>/gi, ' ')
    .replace(/<[^>]+>/g, ' ');
  return decodeHtmlEntities(cleaned)
    .replace(/\s+/g, ' ')
    .trim();
}

function cleanFsmvuTitle(text) {
  return String(text || '')
    .replace(/^\d{1,2}\s+(Ocak|Şubat|Mart|Nisan|Mayıs|Haziran|Temmuz|Ağustos|Eylül|Ekim|Kasım|Aralık)\s+\d{4}\s*/i, '')
    .replace(/^Öğrenci İşleri Direktörlüğü\s*/i, '')
    .replace(/\s+/g, ' ')
    .trim();
}

function extractTurkishDate(text) {
  const months = {
    'ocak': '01', 'şubat': '02', 'mart': '03', 'nisan': '04', 'mayıs': '05', 'haziran': '06',
    'temmuz': '07', 'ağustos': '08', 'eylül': '09', 'ekim': '10', 'kasım': '11', 'aralık': '12'
  };
  const m1 = String(text || '').match(/(\d{1,2})\s+(Ocak|Şubat|Mart|Nisan|Mayıs|Haziran|Temmuz|Ağustos|Eylül|Ekim|Kasım|Aralık)\s+(\d{4})/i);
  if (m1) {
    const day = ('0' + m1[1]).slice(-2);
    const mon = months[normalizeTr(m1[2])] || '01';
    return { display: m1[1] + ' ' + m1[2] + ' ' + m1[3], iso: m1[3] + '-' + mon + '-' + day };
  }
  const m2 = String(text || '').match(/(\d{4})-(\d{2})-(\d{2})/);
  if (m2) {
    return { display: m2[3] + '.' + m2[2] + '.' + m2[1], iso: m2[1] + '-' + m2[2] + '-' + m2[3] };
  }
  return { display: '', iso: '' };
}
