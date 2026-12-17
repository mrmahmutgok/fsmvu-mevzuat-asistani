/* FSMVU Ogrenci Isleri Mevzuat & Prosedur Asistani v1.0.0 — Frontend Controller */
'use strict';

(function () {
  const TAB_TITLES = {
    asistan: 'Yapay Zekâ Mevzuat Asistanı',
    eposta: 'Kurumsal E-Posta Merkezi (@fsm.edu.tr · Taslak Modu)',
    hesaplayicilar: 'ÖİDB Resmî Hesaplayıcılar',
    duyurular: 'Güncel FSMVÜ, YÖK ve Resmî Gazete Duyuruları',
    kutuphane: 'Mevzuat ve Kılavuz Kütüphanesi',
    takvim: '2026–2027 Akademik Takvim',
    kaynaklar: 'Ortak Drive ve Mevzuat Merkezi',
    kvkk: 'Harici Metin KVKK Maskeleyici',
    ayarlar: 'Ayarlar ve Kurumsal İmza'
  };

  const STARTER_PROMPTS = {
    personel: [
      'Azami süresini dolduran öğrenciye verilecek 1. ve 2. ek sınav şartları nelerdir?',
      'Kurum içi yatay geçişte öğrencinin mevcut giriş bursu devam eder mi?',
      'Bütünleme sınavına kimler girebilir ve başarı notu nasıl hesaplanır?',
      'Çift Anadal (ÇAP) başvurusunda minimum GANO, başarı dilimi ve ücret şartları nelerdir?',
      'Reşit öğrencinin not veya kayıt bilgisi velisine verilebilir mi (KVKK)?',
      'Ek Madde-1 (Merkezi Yerleştirme Puanı) ile yatay geçiş şartları nelerdir?'
    ],
    ogrenci: [
      'Tek ders sınavına kimler başvurabilir ve şartları nelerdir?',
      'Mazeret sınavı başvurusu nasıl yapılır ve hangi sınavlarda geçerlidir?',
      'Kayıt dondurma süresi en fazla ne kadardır ve bursumu etkiler mi?',
      'Yaz okulunda başka üniversiteden ders alabilir miyim?',
      'Diploma nasıl teslim alınır? Vekâletle teslim alınabilir mi?',
      'Askerlik erteleme (tecil) yaş ve süre sınırları nelerdir?'
    ]
  };

  const ACTION_TIMEOUTS_MS = {
    oauthSignIn: 210000,
    installUpdate: 600000,
    importFilesDialog: 300000,
    importFolderDialog: 300000,
    saveMailAttachment: 300000,
    saveIcsFile: 300000,
    pickSignatureImage: 300000
  };

  const STORAGE_SESSIONS_KEY = 'fsmvu_chat_sessions_v4';
  const STORAGE_DARK_KEY = 'fsmvu_dark_mode';

  const PRIVACY_PLACEHOLDER_RX = /^(?:AD_SOYAD|TC_KIMLIK|YABANCI_KIMLIK|OGRENCI_NO|TELEFON|EPOSTA|IBAN|SAGLIK_VERISI|BELGE_NO|BARKOD|ADRES|KART_NO|PASAPORT|DOGUM_TARIHI|SIFRE|OZEL_VERI|TARIH)(?:_\d+)?$/i;
  const CITATION_HINT_RX = /(?:yönetmelik|yönerge|kanun|madde|m\.\s*\d|s\.\s*\d|esas|takvim|duyuru|burs|kılavuz|yök|kvkk|fsmvü|2547|6698|7179|geçici)/i;

  const state = {
    bootstrap: null,
    activeTab: 'asistan',
    starterAudience: 'personel',
    sessions: [],
    activeSessionId: null,
    chatHistory: [],
    pendingImageBase64: null,
    pendingImageMime: 'image/png',
    lastQueryForHighlight: '',
    drawerCurrentDocId: '',
    drawerCurrentUrl: '',
    // Mail state
    mailFolder: 'inbox',
    mailCategory: 'Tümü',
    mailMessages: [],
    selectedMailUid: '',
    activeLockedThreadHash: '',
    draftModalContext: null,
    // Filters
    annBoard: 'Tümü',
    libCategory: 'Tümü',
    calPeriod: 'Tümü',
    pendingUpdate: null,
    kvkkLastVault: {},
    privacyBlur: false,
    darkMode: false,
    // Signature studio state
    sigUseImage: false,
    sigImageFileName: '',
    // Dirty-form guards to protect unsaved edits from background sync broadcasts
    settingsDirty: false,
    sigDirty: false
  };

  // =========================================================================
  // WebView2 Async Bridge (Per-Action Timeout)
  // =========================================================================
  let reqSeq = 0;
  const pendingReqs = new Map();

  function invokeHost(action, payload = {}) {
    return new Promise((resolve, reject) => {
      if (!window.chrome || !window.chrome.webview) {
        reject(new Error('Masaüstü uygulama köprüsü bulunamadı.'));
        return;
      }
      const requestId = `req_${++reqSeq}_${Date.now()}`;
      const timeoutMs = ACTION_TIMEOUTS_MS[action] || 95000;
      const timer = setTimeout(() => {
        if (pendingReqs.has(requestId)) {
          pendingReqs.delete(requestId);
          reject(new Error('İşlem zaman aşımına uğradı. Lütfen tekrar deneyin.'));
        }
      }, timeoutMs);

      pendingReqs.set(requestId, { resolve, reject, timer });
      window.chrome.webview.postMessage({ requestId, action, payload });
    });
  }

  function bindHostEvents() {
    if (!window.chrome || !window.chrome.webview) return;
    window.chrome.webview.addEventListener('message', (ev) => {
      const msg = typeof ev.data === 'string' ? safeJsonParse(ev.data) : ev.data;
      if (!msg) return;

      if (msg.type === 'response' && msg.requestId) {
        const entry = pendingReqs.get(msg.requestId);
        if (entry) {
          clearTimeout(entry.timer);
          pendingReqs.delete(msg.requestId);
          if (msg.ok) entry.resolve(msg.data);
          else entry.reject(new Error(msg.error || 'Beklenmeyen bir hata oluştu.'));
        }
        return;
      }

      if (msg.type === 'navigateTab' && msg.tab) {
        switchTab(msg.tab);
      } else if (msg.type === 'announcementsUpdated' || msg.type === 'sharedDriveSynced') {
        if (msg.bootstrap) applyBootstrap(msg.bootstrap, false);
        if (msg.message) showToast(msg.message);
      } else if (msg.type === 'mailLiveDelta') {
        showToast(msg.message || 'Yeni @fsm.edu.tr e-postası geldi!');
        if (state.activeTab === 'eposta') {
          loadMailFolder(state.mailFolder, false);
        } else {
          refreshUnreadBadgeSilently(msg.newCount || 1);
        }
      } else if (msg.type === 'updateAvailable' && msg.update) {
        showUpdateBanner(msg.update);
      } else if (msg.type === 'updateProgress') {
        updateProgressUi(msg.percent, msg.downloadedMb, msg.totalMb, msg.status);
      }
    });
  }

  // =========================================================================
  // Initialization & Global Shortcuts (Ctrl+K, Ctrl+Shift+H, Esc)
  // =========================================================================
  async function init() {
    bindHostEvents();
    loadLocalSessions();
    bindAllEvents();
    renderStarterPrompts();

    window.addEventListener('beforeunload', () => {
      releaseActiveMailLock();
    });

    try {
      const data = await invokeHost('bootstrap');
      applyBootstrap(data, true);
    } catch (err) {
      showToast('Başlatma hatası: ' + err.message, true);
    }
  }

  function applyBootstrap(data, forceFormSync = false) {
    state.bootstrap = data;
    const s = data.settings || {};

    // Apply persisted Dark Mode + keep zero-FOUC localStorage flag synced
    state.darkMode = !!s.darkMode;
    document.body.classList.toggle('dark-mode', state.darkMode);
    try { localStorage.setItem(STORAGE_DARK_KEY, state.darkMode ? '1' : '0'); } catch {}
    const dmBtn = byId('topDarkModeBtn');
    if (dmBtn) dmBtn.textContent = state.darkMode ? '☀️ Açık Mod' : '🌙 Koyu Mod';

    // Sync mail system filter toggle
    const hideSysEl = byId('mailHideSystemToggle');
    if (hideSysEl && typeof s.hideSystemMailAlerts === 'boolean') {
      hideSysEl.checked = s.hideSystemMailAlerts;
    }

    // Update counts
    setText('navDocCount', data.stats?.totalDocs ?? 67);
    setText('navAnnCount', data.stats?.announcementCount ?? 0);
    setText('navCalCount', data.stats?.calendarCount ?? 90);
    setText('wDocs', data.stats?.totalDocs ?? 67);
    setText('wVerifiedFaqs', data.stats?.verifiedFaqCount ?? 30);
    setText('wAnns', data.stats?.announcementCount ?? 0);
    setText('wCal', data.stats?.calendarCount ?? 90);
    setText('sidebarVersion', `Sürüm ${data.appVersion || '1.0.0'} · Doğrulanmış Kurumsal Sürüm`);
    setText(
      'aboutBuildInfo',
      `Sürüm: ${data.appVersion || '1.0.0'} · Derleme: ${data.buildTimestampFormatted || ''} · @fsm.edu.tr Ortak Drive & Gmail Taslak Entegrasyonu`
    );

    // First-launch 1-click sign-in banner visibility
    const onboard = byId('onboardingSignInBanner');
    if (onboard) onboard.style.display = s.oAuthConnected ? 'none' : 'flex';

    updateEngineStatusUi(s, data.quota);
    renderQuotaStrip(s, data.quota);
    renderRightRail();
    renderAnnouncementsView();
    renderLibraryView();
    renderCalendarView();
    renderSourcesView();
    populateSettingsForm(s, forceFormSync);
    updateMailOAuthBar(s);
    renderHistorySelect();
  }

  function bindAllEvents() {
    // Global keyboard shortcuts
    document.addEventListener('keydown', (e) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault();
        const inp = byId('topQuickSearch');
        if (inp) { inp.focus(); inp.select(); }
      } else if ((e.ctrlKey || e.metaKey) && e.shiftKey && e.key.toLowerCase() === 'h') {
        e.preventDefault();
        togglePrivacyBlur();
      } else if (e.key === 'Escape') {
        closeDrawer();
        closeEmailModal();
        closeTransformModal();
      }
    });

    // Sidebar navigation
    document.querySelectorAll('.side-nav-btn[data-tab]').forEach((btn) => {
      btn.addEventListener('click', () => switchTab(btn.dataset.tab));
    });
    document.querySelectorAll('[data-goto]').forEach((btn) => {
      btn.addEventListener('click', () => switchTab(btn.dataset.goto));
    });

    byId('sideOpenFsmMailBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: 'https://mail.google.com/' }));
    byId('sideOpenNotebookBtn')?.addEventListener('click', () => {
      const nbUrl = state.bootstrap?.settings?.notebookUrl || 'https://notebooklm.google.com/';
      invokeHost('openUrl', { url: nbUrl });
    });
    byId('sidebarEngineCard')?.addEventListener('click', () => switchTab('ayarlar'));
    byId('onboardingSignInBtn')?.addEventListener('click', handleOAuthSignIn);

    // Topbar controls
    byId('topDarkModeBtn')?.addEventListener('click', toggleDarkMode);
    byId('topPrivacyToggleBtn')?.addEventListener('click', togglePrivacyBlur);
    byId('topNewChatBtn')?.addEventListener('click', startNewChat);
    byId('chatHistorySelect')?.addEventListener('change', (e) => {
      if (e.target.value) loadChatSession(e.target.value);
    });
    byId('topClearSessionBtn')?.addEventListener('click', deleteCurrentSession);

    const topSearch = byId('topQuickSearch');
    topSearch?.addEventListener('keydown', (e) => {
      if (e.key === 'Enter' && topSearch.value.trim()) {
        const q = topSearch.value.trim();
        switchTab('kutuphane');
        const libInp = byId('libSearchInput');
        if (libInp) { libInp.value = q; handleLibrarySearch(); }
      }
    });

    // Starter tabs
    document.querySelectorAll('#chatWelcome .starter-tab').forEach((tab) => {
      tab.addEventListener('click', () => {
        document.querySelectorAll('#chatWelcome .starter-tab').forEach((t) => t.classList.remove('active'));
        tab.classList.add('active');
        state.starterAudience = tab.dataset.audience || 'personel';
        renderStarterPrompts();
      });
    });

    // Student context chips reset
    byId('ctxResetBtn')?.addEventListener('click', () => {
      ['ctxLevel', 'ctxEntryYear', 'ctxChannel', 'ctxScholarship'].forEach((id) => {
        const el = byId(id);
        if (el) el.value = '';
      });
      showToast('Öğrenci bağlam filtreleri sıfırlandı.');
    });

    // Chat form, auto-resize, paste screenshot (offline OCR), pre-mask
    const chatInput = byId('chatInput');
    byId('chatForm')?.addEventListener('submit', (e) => {
      e.preventDefault();
      sendChatQuestion();
    });
    chatInput?.addEventListener('input', () => autoResizeTextarea(chatInput, 130));
    chatInput?.addEventListener('keydown', (e) => {
      if (e.key === 'Enter' && !e.shiftKey) {
        e.preventDefault();
        sendChatQuestion();
      }
    });
    chatInput?.addEventListener('paste', (e) => {
      const items = e.clipboardData?.items;
      if (!items) return;
      for (const item of items) {
        if (item.type && item.type.startsWith('image/')) {
          e.preventDefault();
          const file = item.getAsFile();
          if (file) attachLocalOcrImage(file);
          return;
        }
      }
    });
    byId('attachImgBtn')?.addEventListener('click', () => byId('attachImgInput')?.click());
    byId('attachImgInput')?.addEventListener('change', (e) => {
      const file = e.target.files?.[0];
      if (file) attachLocalOcrImage(file);
      e.target.value = '';
    });
    byId('removeAttachedImgBtn')?.addEventListener('click', clearAttachedImage);
    byId('chatMaskInputBtn')?.addEventListener('click', async () => {
      const txt = chatInput?.value || '';
      if (!txt.trim()) return showToast('Ön-gizleme için metin yazın.');
      try {
        const res = await invokeHost('kvkkMask', { text: txt, useLegacyXxxxx: false });
        chatInput.value = res.maskedText || txt;
        autoResizeTextarea(chatInput, 130);
        showToast(`🛡️ ${res.maskedItemCount || 0} kişisel veri yerelde gizlendi.`);
      } catch (err) {
        showToast(err.message, true);
      }
    });
    byId('quotaConnectApiBtn')?.addEventListener('click', () => switchTab('ayarlar'));
    byId('quotaRealLinkBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: 'https://aistudio.google.com/rate-limit' }));

    // Mail Center (Draft-Only + Group Guard + Sheets Locks)
    byId('mailOAuthSignInBtn')?.addEventListener('click', handleOAuthSignIn);
    byId('mailOAuthSignOutBtn')?.addEventListener('click', handleOAuthSignOut);
    byId('mailRefreshBtn')?.addEventListener('click', () => loadMailFolder(state.mailFolder, true));
    byId('mailSyncDriveBtn')?.addEventListener('click', handleSyncSharedDrive);
    byId('mailOpenWebBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: 'https://mail.google.com/' }));
    byId('mailQuickManualBtn')?.addEventListener('click', () => openEmailDraftModal({
      to: '', subject: '', body: '', incomingMessage: '', senderName: '', senderEmail: '', threadId: '', inReplyTo: '', groupWarning: ''
    }));
    byId('mailHideSystemToggle')?.addEventListener('change', (e) => {
      const checked = !!e.target.checked;
      renderMailCategoryBar();
      renderMailList();
      invokeHost('saveSettings', { hideSystemMailAlerts: checked }).catch(() => {});
    });
    byId('mailSearchInput')?.addEventListener('input', renderMailList);
    document.querySelectorAll('#mailFolderTabs .folder-tab').forEach((btn) => {
      btn.addEventListener('click', () => {
        releaseActiveMailLock();
        document.querySelectorAll('#mailFolderTabs .folder-tab').forEach((b) => b.classList.remove('active'));
        btn.classList.add('active');
        state.mailFolder = btn.dataset.folder || 'inbox';
        loadMailFolder(state.mailFolder, false);
      });
    });

    // Calculators (4 official engines)
    byId('calcAzamiBtn')?.addEventListener('click', runCalcAzami);
    byId('calcBursBtn')?.addEventListener('click', runCalcBurs);
    byId('calcYatayBtn')?.addEventListener('click', runCalcYatay);
    byId('calcYokBtn')?.addEventListener('click', runCalcYok);

    // Announcements
    byId('annSyncNowBtn')?.addEventListener('click', handleManualSyncAnnouncements);
    byId('annOpenWebBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: 'https://ogrenci.fsm.edu.tr/' }));
    byId('annSearchInput')?.addEventListener('input', renderAnnouncementsView);

    // Library
    byId('libSearchInput')?.addEventListener('input', debounce(handleLibrarySearch, 200));
    byId('libOpenFolderBtn')?.addEventListener('click', () => invokeHost('openDataFolder', { which: 'sources' }));

    // Calendar
    byId('calSearchInput')?.addEventListener('input', renderCalendarView);
    byId('calShowPastToggle')?.addEventListener('change', renderCalendarView);
    byId('calLevelSelect')?.addEventListener('change', renderCalendarView);
    byId('calAudienceSelect')?.addEventListener('change', renderCalendarView);
    byId('calExportAllIcsBtn')?.addEventListener('click', exportFullCalendarIcs);
    byId('calOpenOfficialBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: state.bootstrap?.calendar?.source_url || 'https://ogrenci.fsm.edu.tr/' }));

    // Shared Drive & Admin Sources
    byId('srcSyncDriveNowBtn')?.addEventListener('click', handleSyncSharedDrive);
    byId('srcOpenUserDirBtn')?.addEventListener('click', () => invokeHost('openDataFolder', { which: 'user' }));
    byId('srcImportFilesBtn')?.addEventListener('click', async () => {
      try {
        const cat = byId('importCategoryInput')?.value || 'Yönergeler';
        const r = await invokeHost('importFilesDialog', { category: cat });
        if (!r.cancelled) handleImportFeedback(r);
      } catch (err) {
        showToast(err.message, true);
      }
    });
    byId('srcImportFolderBtn')?.addEventListener('click', async () => {
      try {
        const cat = byId('importCategoryInput')?.value || 'Yönergeler';
        const r = await invokeHost('importFolderDialog', { category: cat });
        if (!r.cancelled) handleImportFeedback(r);
      } catch (err) {
        showToast(err.message, true);
      }
    });
    byId('srcImportUrlBtn')?.addEventListener('click', async () => {
      const url = byId('importUrlInput')?.value.trim();
      const cat = byId('importCategoryInput')?.value || 'Web Kaynağı';
      if (!url) return showToast('Lütfen geçerli bir internet adresi girin.', true);
      showToast('Belge indiriliyor ve taranıyor...');
      try {
        const r = await invokeHost('importFromUrl', { url, category: cat });
        handleImportFeedback(r);
      } catch (err) {
        showToast(err.message, true);
      }
    });
    bindDropZone();

    // External KVKK Masker
    byId('kvkkDemoBtn')?.addEventListener('click', () => {
      byId('kvkkInput').value =
        'Merhaba ben Semanur yıldız 2340022025 Çocuk Gelişimi öğrencisiyim.\n' +
        'Ahmet YILMAZ\n' +
        'T.C. Kimlik No: 10000000146\n' +
        'Telefon: 0532 123 45 67\n' +
        'IBAN: TR330006100519786457841326\n' +
        'Fatih Sultan Mehmet Vakıf Üniversitesi Bahar yarıyılında 2 Kasım 2026 tarihinde Fatih/İstanbul yerleşkesine başvurdum.';
    });
    byId('kvkkClearBtn')?.addEventListener('click', () => {
      byId('kvkkInput').value = '';
      byId('kvkkOutput').value = '';
      setText('kvkkStats', 'Temizlendi.');
    });
    byId('kvkkMaskBtn')?.addEventListener('click', () => runExternalKvkkMask(''));
    byId('kvkkMaskCustomWordBtn')?.addEventListener('click', () => {
      const extra = byId('kvkkCustomWordInput')?.value.trim() || '';
      runExternalKvkkMask(extra);
    });
    byId('kvkkMaskSelectionBtn')?.addEventListener('click', () => {
      const inp = byId('kvkkInput');
      if (!inp) return;
      const start = inp.selectionStart || 0;
      const end = inp.selectionEnd || 0;
      const selected = inp.value.slice(start, end).trim();
      if (!selected) {
        showToast('Önce ham metin kutusunda gizlemek istediğiniz kelimeyi fareyle seçin.', true);
        return;
      }
      if (byId('kvkkCustomWordInput')) byId('kvkkCustomWordInput').value = selected;
      runExternalKvkkMask(selected);
    });
    byId('kvkkCopyBtn')?.addEventListener('click', async () => {
      const txt = byId('kvkkOutput')?.value || '';
      if (!txt) return;
      await invokeHost('copyText', { text: txt, enforceGuard: false });
      showToast('Güvenli gizlenmiş metin kopyalandı.');
    });
    byId('kvkkAskAiBtn')?.addEventListener('click', () => {
      const txt = byId('kvkkOutput')?.value || '';
      if (!txt) return showToast('Önce metni gizleyin.', true);
      switchTab('asistan');
      const inp = byId('chatInput');
      if (inp) {
        inp.value = txt;
        autoResizeTextarea(inp, 130);
        inp.focus();
      }
    });
    byId('kvkkClearVaultBtn')?.addEventListener('click', async () => {
      await invokeHost('kvkkClearVault');
      state.kvkkLastVault = {};
      renderKvkkVaultFields();
      showToast('Geçici bellek temizlendi.');
    });
    byId('kvkkRestoreBtn')?.addEventListener('click', runExternalKvkkRestore);
    byId('kvkkCopyRestoredBtn')?.addEventListener('click', async () => {
      const txt = byId('kvkkRestoredOutput')?.value || '';
      if (!txt) return;
      const res = await invokeHost('copyText', { text: txt, enforceGuard: true });
      if (res.blocked) showToast('⛔ ' + res.message, true);
      else showToast('✓ Gerçek verilerle doldurulmuş metin kopyalandı.');
    });

    // Settings & Visual Corporate Signature Studio
    const markSettingsDirty = () => { state.settingsDirty = true; };
    ['setAiProvider', 'setGeminiPreset', 'setFallbackGeminiPreset', 'setApiKeyInput', 'setAutoSyncAnn', 'setAutoCheckUpdates', 'setMinimizeToTray'].forEach((id) => {
      byId(id)?.addEventListener('change', markSettingsDirty);
      byId(id)?.addEventListener('input', markSettingsDirty);
    });

    byId('setAiProvider')?.addEventListener('change', toggleProviderSettingsVisibility);
    byId('openAiStudioBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: 'https://aistudio.google.com/apikey' }));
    byId('clearApiKeyBtn')?.addEventListener('click', async () => {
      const r = await invokeHost('saveSettings', { clearApiKey: true });
      state.settingsDirty = false;
      if (r.bootstrap) applyBootstrap(r.bootstrap, true);
      showToast('Kişisel anahtar temizlendi (varsa Ortak Drive anahtarı aktif kalır).');
    });
    byId('testAiBtn')?.addEventListener('click', handleTestAiConnection);
    byId('saveSettingsBtn')?.addEventListener('click', handleSaveSettings);
    byId('checkUpdatesNowBtn')?.addEventListener('click', handleCheckUpdatesManual);

    // Visual Signature Studio tabs & inputs
    byId('sigModeTemplateBtn')?.addEventListener('click', () => {
      state.sigDirty = true;
      setSignatureMode(false);
    });
    byId('sigModeImageBtn')?.addEventListener('click', () => {
      state.sigDirty = true;
      setSignatureMode(true);
    });
    byId('pickSigImgBtn')?.addEventListener('click', handlePickSignatureImage);
    byId('clearSigImgBtn')?.addEventListener('click', () => {
      state.sigDirty = true;
      state.sigImageFileName = '';
      updateSignatureImageUi();
      refreshCorporateSignaturePreview();
    });
    ['sigProfFullName', 'sigProfTitle', 'sigProfDept', 'sigProfCampus', 'sigProfPhone', 'sigProfExt', 'sigProfEmail'].forEach((id) => {
      byId(id)?.addEventListener('input', debounce(() => {
        state.sigDirty = true;
        refreshCorporateSignaturePreview();
      }, 180));
    });
    byId('saveCorporateSigBtn')?.addEventListener('click', handleSaveCorporateSignature);

    // Update Banner
    byId('updateInstallNowBtn')?.addEventListener('click', handleInstallSignedUpdate);
    byId('updateReleasePageBtn')?.addEventListener('click', () => {
      if (state.pendingUpdate?.releasePageUrl) invokeHost('openUrl', { url: state.pendingUpdate.releasePageUrl });
    });
    byId('updateDismissBtn')?.addEventListener('click', () => { byId('updateBanner').style.display = 'none'; });

    // Drawer & Modals
    byId('drawerCloseBtn')?.addEventListener('click', closeDrawer);
    byId('docDrawerBackdrop')?.addEventListener('click', (e) => { if (e.target === byId('docDrawerBackdrop')) closeDrawer(); });
    byId('drawerOpenExternalBtn')?.addEventListener('click', () => {
      if (state.drawerCurrentDocId) invokeHost('openDocumentExternal', { docId: state.drawerCurrentDocId });
    });
    byId('drawerOpenUrlBtn')?.addEventListener('click', () => {
      if (state.drawerCurrentUrl) invokeHost('openUrl', { url: state.drawerCurrentUrl });
    });

    byId('emailModalCloseBtn')?.addEventListener('click', closeEmailModal);
    byId('emRegenerateBtn')?.addEventListener('click', regenerateEmailDraftInModal);
    byId('emApplyFillBtn')?.addEventListener('click', applyLocalFillToDraftModal);
    byId('emCopyAllBtn')?.addEventListener('click', copyDraftFromModalGuarded);
    byId('emSaveGmailDraftBtn')?.addEventListener('click', saveGmailDraftAndOpenWebmail);

    byId('transformModalCloseBtn')?.addEventListener('click', closeTransformModal);
    byId('transformModalCopyBtn')?.addEventListener('click', async () => {
      const txt = byId('transformModalText')?.value || '';
      const res = await invokeHost('copyText', { text: txt, enforceGuard: true });
      if (res.blocked) showToast('⛔ ' + res.message, true);
      else showToast('✓ Metin kopyalandı.');
    });
    byId('transformModalToDraftBtn')?.addEventListener('click', () => {
      const txt = byId('transformModalText')?.value || '';
      const title = byId('transformModalTitle')?.textContent || 'FSMVÜ Bilgilendirme';
      closeTransformModal();
      openEmailDraftModal({ to: '', subject: title, body: txt });
    });
  }

  // =========================================================================
  // Theme, Privacy Blur & Tab Switching
  // =========================================================================
  async function toggleDarkMode() {
    state.darkMode = !state.darkMode;
    document.body.classList.toggle('dark-mode', state.darkMode);
    try { localStorage.setItem(STORAGE_DARK_KEY, state.darkMode ? '1' : '0'); } catch {}
    const btn = byId('topDarkModeBtn');
    if (btn) btn.textContent = state.darkMode ? '☀️ Açık Mod' : '🌙 Koyu Mod';
    try { await invokeHost('saveSettings', { darkMode: state.darkMode }); } catch {}
  }

  function togglePrivacyBlur() {
    state.privacyBlur = !state.privacyBlur;
    document.body.classList.toggle('privacy-blur', state.privacyBlur);
    const btn = byId('topPrivacyToggleBtn');
    if (btn) {
      btn.classList.toggle('btn-red', state.privacyBlur);
      btn.classList.toggle('btn-outline', !state.privacyBlur);
      btn.textContent = state.privacyBlur ? '🙈 Gizlilik AÇIK' : '👁️ Ekran Gizliliği';
    }
    showToast(state.privacyBlur ? 'Ekran Gizliliği açıldı (Ctrl+Shift+H ile kapatabilirsiniz).' : 'Ekran Gizliliği kapatıldı.');
  }

  function switchTab(tab) {
    if (state.activeTab === 'eposta' && tab !== 'eposta') {
      releaseActiveMailLock();
    }
    state.activeTab = tab;
    document.querySelectorAll('.side-nav-btn').forEach((b) => b.classList.toggle('active', b.dataset.tab === tab));
    document.querySelectorAll('.view-panel').forEach((p) => p.classList.toggle('active', p.id === `view-${tab}`));
    setText('topbarHeading', TAB_TITLES[tab] || 'FSMVÜ Mevzuat Asistanı');
    const chatCtrl = byId('topbarChatControls');
    if (chatCtrl) chatCtrl.style.display = tab === 'asistan' ? 'flex' : 'none';

    if (tab === 'eposta' && state.bootstrap?.settings?.oAuthConnected && state.mailMessages.length === 0) {
      loadMailFolder('inbox', false);
    }
  }

  // =========================================================================
  // Chat, Local Offline OCR, Student Context Chips, Clickable Evidence
  // =========================================================================
  function renderStarterPrompts() {
    const grid = byId('starterPromptGrid');
    if (!grid) return;
    const prompts = STARTER_PROMPTS[state.starterAudience] || STARTER_PROMPTS.personel;
    grid.innerHTML = prompts.map((p) => `<button type="button" class="starter-btn">${escapeHtml(p)}</button>`).join('');
    grid.querySelectorAll('.starter-btn').forEach((btn, idx) => {
      btn.addEventListener('click', () => {
        const inp = byId('chatInput');
        if (inp) {
          inp.value = prompts[idx];
          autoResizeTextarea(inp, 130);
        }
        sendChatQuestion();
      });
    });
  }

  function attachLocalOcrImage(file) {
    if (file.size > 15 * 1024 * 1024) {
      showToast('Görsel 15 MB sınırını aşıyor. Lütfen daha küçük bir ekran görüntüsü seçin.', true);
      return;
    }
    const reader = new FileReader();
    reader.onload = () => {
      state.pendingImageBase64 = reader.result;
      state.pendingImageMime = file.type || 'image/png';
      const bar = byId('attachedImgBar');
      const thumb = byId('attachedImgThumb');
      if (thumb) thumb.src = reader.result;
      if (bar) bar.style.display = 'flex';
      showToast('🛡️ Belge görseli eklendi — Gönderildiğinde bilgisayarda çevrimdışı okunup kişisel veriler gizlenecek.');
    };
    reader.readAsDataURL(file);
  }

  function clearAttachedImage() {
    state.pendingImageBase64 = null;
    const bar = byId('attachedImgBar');
    if (bar) bar.style.display = 'none';
  }

  function getSelectedStudentContext() {
    return {
      level: byId('ctxLevel')?.value || '',
      entryYear: byId('ctxEntryYear')?.value || '',
      admissionChannel: byId('ctxChannel')?.value || '',
      scholarshipStatus: byId('ctxScholarship')?.value || ''
    };
  }

  async function sendChatQuestion() {
    const inp = byId('chatInput');
    const q = (inp?.value || '').trim();
    const img = state.pendingImageBase64;
    if (!q && !img) return;

    const welcome = byId('chatWelcome');
    if (welcome) welcome.style.display = 'none';

    const ctx = getSelectedStudentContext();
    state.lastQueryForHighlight = q;
    appendUserBubble(q || '📷 [Ekran görüntüsü — Çevrimdışı Belge Okuma + KVKK Korumalı]', !!img);

    inp.value = '';
    autoResizeTextarea(inp, 130);
    clearAttachedImage();

    const loadingEl = appendLoadingBubble();
    const sendBtn = byId('chatSendBtn');
    if (sendBtn) sendBtn.disabled = true;

    try {
      const resp = await invokeHost('chatAsk', {
        question: q,
        history: state.chatHistory.slice(-6),
        imageBase64: img,
        imageMimeType: state.pendingImageMime,
        studentContext: ctx
      });

      loadingEl.remove();
      appendAssistantBubble(resp, q);

      if (!resp.isSmallTalk) {
        const safeUserText = (resp.maskedItemCount > 0 && resp.maskedQueryPreview)
          ? resp.maskedQueryPreview
          : (q || '[Çevrimdışı Okunan Belge]');
        state.chatHistory.push({ role: 'user', content: safeUserText });
        state.chatHistory.push({ role: 'assistant', content: resp.answerMarkdown || '' });
        if (state.chatHistory.length > 16) state.chatHistory = state.chatHistory.slice(-12);
        saveActiveSessionKvkkSafe(safeUserText, resp);
      }

      if (resp.quota) renderQuotaStrip(state.bootstrap?.settings || {}, resp.quota);
    } catch (err) {
      loadingEl.remove();
      appendAssistantBubble({
        answerMarkdown: `⚠️ Yanıt üretilirken bir sorun oluştu: ${err.message}`,
        modeLabel: 'Uyarı'
      }, q);
    } finally {
      if (sendBtn) sendBtn.disabled = false;
    }
  }

  function appendUserBubble(text, hasOcrImg) {
    const box = byId('chatMessages');
    const div = document.createElement('div');
    div.className = 'chat-bubble user';
    div.innerHTML = `<div class="msg-body">${escapeHtml(text).replace(/\n/g, '<br/>')}${hasOcrImg ? '<div style="margin-top:4px;font-size:11px;opacity:0.86;">🛡️ Çevrimdışı belge okuma ile metne çevrildi</div>' : ''}</div>`;
    box.appendChild(div);
    box.scrollTop = box.scrollHeight;
  }

  function appendLoadingBubble() {
    const box = byId('chatMessages');
    const div = document.createElement('div');
    div.className = 'chat-bubble assistant';
    div.innerHTML = `<div class="msg-meta"><span class="msg-badge">FSMVÜ Mevzuat</span></div><div class="msg-body"><em>Resmî mevzuat, YÖK üst kuralları ve KVKK gizlilik koruması kontrol ediliyor...</em></div>`;
    box.appendChild(div);
    box.scrollTop = box.scrollHeight;
    return div;
  }

  function appendAssistantBubble(resp, originalQuery) {
    const box = byId('chatMessages');
    const div = document.createElement('div');
    div.className = 'chat-bubble assistant';

    const citations = resp.citations || [];
    const renderedMd = renderMarkdownWithClickableCitations(resp.answerMarkdown || '', citations);

    const cachePill = resp.servedFromCache
      ? `<span class="cache-pill-badge">${escapeHtml(resp.cacheLabel || '⚡ Anlık Hazır Cevap')}</span>`
      : '';
    const fallbackBanner = resp.fallbackNotice
      ? `<div class="group-guard-banner" style="margin:6px 0;">ℹ️ ${escapeHtml(resp.fallbackNotice)}</div>`
      : '';

    const maskedPreviewHtml = resp.maskedQueryPreview && resp.maskedItemCount > 0
      ? `<details class="masked-preview-details"><summary>🛡️ Kişisel Veri Koruması Önizlemesi (${resp.maskedItemCount} bilgi gizlendi)</summary><div class="masked-preview-body">${escapeHtml(resp.maskedQueryPreview)}</div></details>`
      : '';

    const citePillsHtml = citations.length > 0
      ? `<div class="citations-row">${citations.map((c, idx) =>
          `<button type="button" class="cite-pill" data-cidx="${idx}" title="Resmî tam madde metnini aç">📖 ${escapeHtml(c.title)} ${c.fileType === 'PDF' ? `(s.${c.page})` : ''} · <small>${escapeHtml(c.normLevel || '')}</small></button>`
        ).join('')}</div>`
      : '';

    const actionsHtml = !resp.isSmallTalk
      ? `<div class="msg-actions-row">
          <button type="button" class="btn btn-outline btn-sm act-copy">📋 Kopyala</button>
          <button type="button" class="btn btn-teal-soft btn-sm act-draft">✉️ Gmail Taslağı</button>
          <button type="button" class="btn btn-outline btn-sm act-ebys">📄 EBYS Üst Yazı</button>
          <button type="button" class="btn btn-outline btn-sm act-en">🇬🇧 İngilizce Yanıt</button>
        </div>`
      : '';

    const followUpsHtml = (resp.followUps || []).length > 0
      ? `<div class="followups-row">${resp.followUps.map((f) => `<button type="button" class="followup-chip">${escapeHtml(f)}</button>`).join('')}</div>`
      : '';

    div.innerHTML = `
      <div class="msg-meta">
        <span class="msg-badge">${escapeHtml(resp.modeLabel || 'Mevzuat Asistanı')}</span>
        ${cachePill}
      </div>
      ${fallbackBanner}
      <div class="msg-body">${renderedMd}</div>
      ${maskedPreviewHtml}
      ${citePillsHtml}
      ${actionsHtml}
      ${followUpsHtml}
    `;

    // Clickable citation pills & inline [Belge, m.X] buttons -> Evidence Drawer
    div.querySelectorAll('.cite-pill, .inline-cite-btn').forEach((btn) => {
      btn.addEventListener('click', () => {
        const idx = Number(btn.dataset.cidx || 0);
        const c = citations[idx] || citations[0];
        if (c) openEvidenceDrawer(c, originalQuery);
      });
    });

    // 4 One-click output buttons
    div.querySelector('.act-copy')?.addEventListener('click', async () => {
      const res = await invokeHost('copyText', { text: resp.answerMarkdown || '', enforceGuard: true });
      if (res.blocked) showToast('⛔ ' + res.message, true);
      else showToast('✓ Yanıt panoya kopyalandı.');
    });
    div.querySelector('.act-draft')?.addEventListener('click', () => {
      openEmailDraftModal({
        to: '',
        subject: originalQuery ? `Bilgilendirme: ${originalQuery.slice(0, 60)}` : 'FSMVÜ Öğrenci İşleri Bilgilendirmesi',
        body: stripMarkdownForEmail(resp.answerMarkdown || ''),
        existingAnswer: resp.answerMarkdown || ''
      });
    });
    div.querySelector('.act-ebys')?.addEventListener('click', () => runOutputTransform(resp.answerMarkdown || '', 'ebys_ustyazi'));
    div.querySelector('.act-en')?.addEventListener('click', () => runOutputTransform(resp.answerMarkdown || '', 'english_reply'));

    div.querySelectorAll('.followup-chip').forEach((chip) => {
      chip.addEventListener('click', () => {
        const inp = byId('chatInput');
        if (inp) inp.value = chip.textContent;
        sendChatQuestion();
      });
    });

    box.appendChild(div);
    box.scrollTop = box.scrollHeight;
  }

  function renderMarkdownWithClickableCitations(md, citations) {
    let html = escapeHtml(md)
      .replace(/^### (.+)$/gm, '<h4>$1</h4>')
      .replace(/\*\*(.+?)\*\*/g, '<strong>$1</strong>')
      .replace(/`([^`]+)`/g, '<code>$1</code>')
      .replace(/^&gt; (.+)$/gm, '<blockquote>$1</blockquote>')
      .replace(/^- (.+)$/gm, '<li>$1</li>')
      .replace(/\n\n/g, '</p><p>')
      .replace(/\n/g, '<br/>');

    if (citations && citations.length > 0) {
      html = html.replace(/\[([^\[\]]{4,110})\]/g, (full, inner) => {
        if (PRIVACY_PLACEHOLDER_RX.test(inner.trim())) return full;

        const innerTokens = normalizeTr(inner).split(/[^a-z0-9]+/).filter((t) => t.length >= 3);
        let bestIdx = -1;
        let bestScore = 0;

        citations.forEach((c, idx) => {
          const hay = normalizeTr(`${c.title || ''} ${c.heading || ''} ${c.category || ''}`);
          let score = 0;
          innerTokens.forEach((tok) => {
            if (hay.includes(tok)) score += tok.length >= 5 ? 3 : 1;
          });
          if (score > bestScore) {
            bestScore = score;
            bestIdx = idx;
          }
        });

        if (bestIdx < 0) {
          if (!CITATION_HINT_RX.test(inner)) return full;
          bestIdx = 0;
        }
        return `<button type="button" class="inline-cite-btn" data-cidx="${bestIdx}" title="Tam madde metnini aç">📄 ${inner}</button>`;
      });
    }
    return `<p>${html}</p>`;
  }

  function openEvidenceDrawer(citation, query) {
    state.drawerCurrentDocId = citation.docId || '';
    state.drawerCurrentUrl = citation.sourceUrl || '';
    setText('drawerCategory', `MEVZUAT DAYANAĞI · ${citation.normLevel || citation.category || 'Resmî Kaynak'} · ${citation.validityStatus || 'Yürürlükte'}`);
    setText('drawerTitle', citation.title || 'Resmî Mevzuat Dayanağı');

    const pdfFrame = byId('drawerPdfFrame');
    const annFrame = byId('drawerAnnFrame');
    const richDiv = byId('drawerRichHtml');
    const textDiv = byId('drawerTextContent');
    pdfFrame.style.display = 'none';
    if (annFrame) annFrame.style.display = 'none';
    textDiv.style.display = 'none';
    richDiv.style.display = 'block';

    const bodyText = citation.fullText || citation.excerpt || '';
    const highlightedBody = highlightQueryTerms(escapeHtml(bodyText), query || state.lastQueryForHighlight);
    const pdfBtnHtml = citation.fileType === 'PDF' && citation.relativePath
      ? `<button type="button" class="btn btn-teal btn-sm" id="evOpenPdfPageBtn">📄 Orijinal PDF'i Sayfa ${citation.page || 1}'de Aç</button>`
      : '';

    richDiv.innerHTML = `
      <div class="evidence-meta-strip">
        <span><strong>Mevzuat Düzeyi:</strong> ${escapeHtml(citation.normLevel || 'Kurumsal Kaynak')}</span>
        <span><strong>Durum:</strong> ${escapeHtml(citation.validityStatus || 'Yürürlükte')}</span>
        ${citation.heading ? `<span><strong>Madde / Bölüm:</strong> ${escapeHtml(citation.heading)}</span>` : ''}
        ${citation.fileType === 'PDF' ? `<span><strong>Sayfa:</strong> ${citation.page || 1}</span>` : ''}
      </div>
      <div class="evidence-highlight" style="white-space:pre-wrap;line-height:1.72;font-size:14px;">${highlightedBody}</div>
      <div style="margin-top:16px;display:flex;gap:8px;flex-wrap:wrap;">
        ${pdfBtnHtml}
      </div>
    `;

    byId('evOpenPdfPageBtn')?.addEventListener('click', () => {
      const host = citation.isUserAdded ? 'https://kullanici.fsmvu.local' : 'https://kaynaklar.fsmvu.local';
      richDiv.style.display = 'none';
      pdfFrame.style.display = 'block';
      pdfFrame.src = `${host}/${encodeURI(citation.relativePath)}#page=${citation.page || 1}`;
    });

    byId('drawerOpenUrlBtn').style.display = state.drawerCurrentUrl ? 'inline-flex' : 'none';
    byId('drawerOpenExternalBtn').style.display = state.drawerCurrentDocId && !citation.isAnnouncement ? 'inline-flex' : 'none';
    byId('docDrawerBackdrop').classList.add('open');
  }

  async function runOutputTransform(sourceMarkdown, format) {
    showToast(format === 'english_reply' ? '🇬🇧 Resmî İngilizce yanıt hazırlanıyor...' : '📄 EBYS Üst Yazı formatı hazırlanıyor...');
    try {
      const res = await invokeHost('transformAnswer', { sourceMarkdown, format });
      setText('transformModalKicker', `RESMÎ METİN HAZIRLAYICI · ${res.modeLabel || ''}`);
      setText('transformModalTitle', res.title || 'Hazırlanan Resmî Metin');
      byId('transformModalText').value = res.text || '';
      byId('transformModalBackdrop').classList.add('open');
    } catch (err) {
      showToast('Dönüştürme tamamlanamadı: ' + err.message, true);
    }
  }

  function closeTransformModal() {
    byId('transformModalBackdrop')?.classList.remove('open');
  }

  // =========================================================================
  // Mail Center (@fsm.edu.tr · Draft-Only · Group Guard · Direct Sheets Lock)
  // =========================================================================
  function updateMailOAuthBar(settings) {
    const connected = !!settings.oAuthConnected;
    const pill = byId('mailConnStatusPill');
    if (pill) {
      pill.textContent = connected ? `🟢 ${settings.oAuthUserEmail} · Canlı Dinleniyor` : '⚪ @fsm.edu.tr Bağlı Değil';
      pill.classList.toggle('connected', connected);
    }
    byId('mailOAuthSignInBtn').style.display = connected ? 'none' : 'inline-flex';
    byId('mailRefreshBtn').style.display = connected ? 'inline-flex' : 'none';
    byId('mailSyncDriveBtn').style.display = connected ? 'inline-flex' : 'none';
    byId('mailOAuthSignOutBtn').style.display = connected ? 'inline-flex' : 'none';
  }

  async function handleOAuthSignIn() {
    showToast('Tarayıcıda @fsm.edu.tr Google oturum açma ekranı açılıyor...');
    try {
      const res = await invokeHost('oauthSignIn');
      if (res.bootstrap) applyBootstrap(res.bootstrap, false);
      if (res.ok) {
        showToast('✓ ' + res.message);
        await loadMailFolder('inbox', true);
      } else {
        showToast('⚠️ ' + res.message, true);
      }
    } catch (err) {
      showToast('Giriş tamamlanamadı: ' + err.message, true);
    }
  }

  function releaseActiveMailLock() {
    if (!state.activeLockedThreadHash) return;
    const hash = state.activeLockedThreadHash;
    state.activeLockedThreadHash = '';
    invokeHost('releaseMailLock', { threadIdHash: hash }).catch(() => {});
  }

  async function handleOAuthSignOut() {
    releaseActiveMailLock();
    try {
      const res = await invokeHost('oauthSignOut');
      state.mailMessages = [];
      state.selectedMailUid = '';
      if (res.bootstrap) applyBootstrap(res.bootstrap, false);

      const badge = byId('navMailBadge');
      if (badge) { badge.textContent = '0'; badge.style.display = 'none'; }
      const catBar = byId('mailCategoryBar');
      if (catBar) catBar.innerHTML = '';

      const listPane = byId('mailListPane');
      if (listPane) {
        listPane.innerHTML = `
          <div class="empty-state-box">
            <div class="empty-ico">🔐</div>
            <h3>@fsm.edu.tr Kurumsal E-Posta Merkezi</h3>
            <p>Oturum kapatıldı. E-postalarınızı görmek için yeniden <strong>@fsm.edu.tr ile Giriş Yap</strong> düğmesine tıklayın.</p>
          </div>`;
      }
      const detailPane = byId('mailDetailPane');
      if (detailPane) {
        detailPane.innerHTML = `
          <div class="empty-state-box">
            <div class="empty-ico">📝</div>
            <h3>İncelemek İçin Bir E-Posta Seçin</h3>
            <p>Kurumsal hesabınızla giriş yaptığınızda gelen iletiler ve ekleri burada görüntülenir.</p>
          </div>`;
      }
      showToast(res.message || 'Oturum kapatıldı.');
    } catch (err) {
      showToast('Çıkış hatası: ' + err.message, true);
    }
  }

  async function handleSyncSharedDrive() {
    showToast('☁️ @fsm.edu.tr Ortak Drive eşitleniyor...');
    try {
      const res = await invokeHost('syncSharedDrive');
      if (res.bootstrap) applyBootstrap(res.bootstrap, false);
      showToast(res.result?.message || 'Ortak Drive eşitlemesi tamamlandı.', !res.ok);
    } catch (err) {
      showToast('Ortak Drive eşitleme hatası: ' + err.message, true);
    }
  }

  async function refreshUnreadBadgeSilently(deltaFallback) {
    try {
      const res = await invokeHost('fetchInbox', { folderKey: 'inbox', limit: 20 });
      if (res && res.ok) {
        updateMailUnreadBadge(res.unreadCount || 0);
        return;
      }
    } catch {}
    const badge = byId('navMailBadge');
    if (badge) {
      const cur = parseInt(badge.textContent || '0', 10) || 0;
      updateMailUnreadBadge(cur + (deltaFallback || 1));
    }
  }

  function updateMailUnreadBadge(count) {
    const badge = byId('navMailBadge');
    if (!badge) return;
    badge.textContent = String(count);
    badge.style.display = count > 0 ? 'inline-flex' : 'none';
  }

  async function loadMailFolder(folderKey, notify) {
    const listPane = byId('mailListPane');
    if (listPane) listPane.innerHTML = `<div class="empty-state-box"><p>E-postalar yükleniyor...</p></div>`;
    try {
      const res = await invokeHost('fetchInbox', { folderKey, limit: 30 });
      if (!res.ok) {
        listPane.innerHTML = `<div class="empty-state-box"><p>${escapeHtml(res.message)}</p></div>`;
        return;
      }
      state.mailMessages = res.messages || [];
      if (folderKey === 'inbox') {
        updateMailUnreadBadge(res.unreadCount || 0);
      }
      renderMailCategoryBar();
      renderMailList();
      if (notify) showToast(res.message || 'E-postalar güncellendi.');
    } catch (err) {
      listPane.innerHTML = `<div class="empty-state-box"><p>Yükleme hatası: ${escapeHtml(err.message)}</p></div>`;
    }
  }

  function getVisibleBaseMails() {
    const hideSys = byId('mailHideSystemToggle')?.checked !== false;
    return state.mailMessages.filter((m) => !(hideSys && m.isSystemNotification));
  }

  function renderMailCategoryBar() {
    const bar = byId('mailCategoryBar');
    if (!bar) return;
    const base = getVisibleBaseMails();
    const counts = { 'Tümü': base.length };
    base.forEach((m) => {
      const c = m.category || 'Genel';
      counts[c] = (counts[c] || 0) + 1;
    });
    const order = ['Tümü', 'Mezuniyet & Diploma', 'Sınav & Not', 'Yatay Geçiş / ÇAP', 'Burs & Ücret', 'Kayıt & Ders İşlemleri', 'Genel', 'Sistem & Bildirim'];
    const present = order.filter((k) => counts[k] > 0 || k === 'Tümü');
    if (!present.includes(state.mailCategory)) state.mailCategory = 'Tümü';

    bar.innerHTML = present.map((c) =>
      `<button type="button" class="cat-pill ${state.mailCategory === c ? 'active' : ''}" data-cat="${escapeHtml(c)}">${escapeHtml(c)} (${counts[c] || 0})</button>`
    ).join('');
    bar.querySelectorAll('.cat-pill').forEach((btn) => {
      btn.addEventListener('click', () => {
        state.mailCategory = btn.dataset.cat;
        renderMailCategoryBar();
        renderMailList();
      });
    });
  }

  function renderMailList() {
    const pane = byId('mailListPane');
    if (!pane) return;
    const q = (byId('mailSearchInput')?.value || '').trim().toLocaleLowerCase('tr-TR');
    const list = getVisibleBaseMails().filter((m) => {
      if (state.mailCategory !== 'Tümü' && m.category !== state.mailCategory) return false;
      if (!q) return true;
      return `${m.fromName} ${m.subject} ${m.preview}`.toLocaleLowerCase('tr-TR').includes(q);
    });

    if (list.length === 0) {
      pane.innerHTML = `<div class="empty-state-box"><p>Bu filtreye uygun e-posta bulunamadı.</p></div>`;
      return;
    }

    pane.innerHTML = list.map((m) => {
      const lockHtml = m.lockStatus === 'LOCKED'
        ? `<span class="mail-lock-badge">🔒 İnceleniyor (${escapeHtml(m.lockedByName || 'Personel')})</span>`
        : m.lockStatus === 'DRAFTED'
          ? `<span class="mail-lock-badge drafted">📝 Taslak Hazır (${escapeHtml(m.lockedByName || 'Personel')})</span>`
          : '';
      const attBadge = (m.attachments || []).length > 0 ? ` 📎${m.attachments.length}` : '';
      return `
        <div class="mail-item ${m.uid === state.selectedMailUid ? 'active' : ''} ${m.isUnread ? 'unread' : ''}" data-uid="${escapeHtml(m.uid)}">
          <div class="mail-item-top">
            <strong>${m.isUnread ? '• ' : ''}${escapeHtml(m.fromName)}</strong>
            <span>${escapeHtml(m.dateDisplay)}${attBadge}</span>
          </div>
          <div class="mail-item-subj">${escapeHtml(m.subject)}</div>
          <div class="mail-item-prev">${escapeHtml(m.preview)}</div>
          <div class="mail-item-tags"><span class="cat-badge">${escapeHtml(m.category)}</span>${lockHtml}</div>
        </div>`;
    }).join('');

    pane.querySelectorAll('.mail-item').forEach((el) => {
      el.addEventListener('click', () => {
        const msg = state.mailMessages.find((x) => x.uid === el.dataset.uid);
        if (msg) selectMailMessage(msg);
      });
    });
  }

  function wrapMailHtmlWithCsp(rawHtml) {
    const bg = state.darkMode ? '#10222E' : '#FFFFFF';
    const fg = state.darkMode ? '#E8F2F7' : '#02141C';
    const linkCol = state.darkMode ? '#5BD4F0' : '#006580';
    return `<!DOCTYPE html>
<html lang="tr">
<head>
<meta charset="UTF-8" />
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data: cid:;" />
<style>
  body { margin: 12px; font-family: 'Inter', 'Segoe UI', sans-serif; font-size: 13.5px; line-height: 1.62; color: ${fg}; background: ${bg}; word-break: break-word; }
  a { color: ${linkCol}; }
  img { max-width: 100%; height: auto; }
  table { max-width: 100%; border-collapse: collapse; }
</style>
</head>
<body>${rawHtml}</body>
</html>`;
  }

  async function selectMailMessage(m) {
    if (state.activeLockedThreadHash && state.activeLockedThreadHash !== m.threadIdHash) {
      releaseActiveMailLock();
    }

    state.selectedMailUid = m.uid;
    renderMailList();

    // Acquire zero-PII 10-staff collision lock directly via Google Sheets API
    if (m.threadIdHash && !m.isSystemNotification) {
      state.activeLockedThreadHash = m.threadIdHash;
      invokeHost('acquireMailLock', { threadIdHash: m.threadIdHash }).then((lr) => {
        if (lr && lr.conflict) showToast('⚠️ ' + lr.message, true);
      }).catch(() => {});
    }

    const detail = byId('mailDetailPane');
    const groupBanner = m.isGroupForwarded && m.groupWarning
      ? `<div class="group-guard-banner">${escapeHtml(m.groupWarning)}</div>`
      : '';

    const attsHtml = (m.attachments || []).length > 0
      ? `<div class="mail-att-box">
           <div class="drawer-kicker" style="margin-bottom:6px;">EKLİ DOSYALAR (${m.attachments.length}) — PDF / WORD / EXCEL</div>
           <div class="att-chips-row">${m.attachments.map((a, i) => `
             <div class="att-chip">
               <span>📎 ${escapeHtml(a.fileName)} (${Math.max(1, Math.round((a.sizeBytes || 0) / 1024))} KB)</span>
               <button type="button" class="btn btn-teal-soft btn-xs att-open-btn" data-idx="${i}">Aç</button>
               <button type="button" class="btn btn-outline btn-xs att-save-btn" data-idx="${i}">Kaydet</button>
             </div>`).join('')}
           </div>
         </div>`
      : '';

    detail.innerHTML = `
      <div class="mail-detail-head">
        <div>
          <h3 style="margin:0 0 4px;">${escapeHtml(m.subject)}</h3>
          <div class="section-sub">
            <strong>Kimden:</strong> ${escapeHtml(m.fromName)} &lt;${escapeHtml(m.fromAddress)}&gt; · ${escapeHtml(m.dateDisplay)}
            ${m.safeReplyRecipient ? `<br/><strong>Güvenli Yanıt Alıcısı:</strong> <code>${escapeHtml(m.safeReplyRecipient)}</code>` : ''}
          </div>
        </div>
        <div class="btn-group-wrap">
          <button type="button" class="btn btn-red btn-sm" id="mailAiDraftBtn">🤖 KVKK Korumalı Taslak Üret</button>
        </div>
      </div>
      ${groupBanner}
      ${attsHtml}
      <div class="mail-detail-body">${m.htmlBody ? `<iframe id="mailHtmlPreviewFrame" class="mail-html-frame" sandbox="allow-popups allow-popups-to-escape-sandbox"></iframe>` : `<pre style="white-space:pre-wrap;font-family:inherit;margin:0;">${escapeHtml(m.bodyText || '')}</pre>`}</div>
    `;

    if (m.htmlBody) {
      const iframe = byId('mailHtmlPreviewFrame');
      if (iframe) iframe.srcdoc = wrapMailHtmlWithCsp(m.htmlBody);
    }

    detail.querySelectorAll('.att-open-btn').forEach((btn) => {
      btn.addEventListener('click', async () => {
        const a = m.attachments[Number(btn.dataset.idx)];
        showToast(`Açılıyor: ${a.fileName}...`);
        try {
          const r = await invokeHost('openMailAttachment', { uid: m.uid, attachmentId: a.attachmentId, fileName: a.fileName });
          showToast(r.message || (r.ok ? 'Açıldı.' : 'Açılamadı.'), !r.ok);
        } catch (err) {
          showToast(err.message, true);
        }
      });
    });
    detail.querySelectorAll('.att-save-btn').forEach((btn) => {
      btn.addEventListener('click', async () => {
        const a = m.attachments[Number(btn.dataset.idx)];
        try {
          const r = await invokeHost('saveMailAttachment', { uid: m.uid, attachmentId: a.attachmentId, fileName: a.fileName });
          if (!r.cancelled) showToast(r.message || 'Kaydedildi.', !r.ok);
        } catch (err) {
          showToast(err.message, true);
        }
      });
    });

    byId('mailAiDraftBtn')?.addEventListener('click', async () => {
      showToast('🤖 E-posta ve ekleri KVKK korumasıyla analiz ediliyor...');
      try {
        const draft = await invokeHost('draftEmail', {
          uid: m.uid,
          subject: m.subject,
          message: m.bodyText,
          senderName: m.fromName,
          senderEmail: m.fromAddress,
          replyToEmail: m.replyToAddress,
          tone: 'ogrenci',
          attachments: m.attachments || []
        });
        openEmailDraftModal({
          to: m.safeReplyRecipient || '',
          subject: draft.subject || `Ynt: ${m.subject}`,
          body: draft.body || '',
          threadId: m.threadId || '',
          inReplyTo: m.messageId || '',
          incomingMessage: m.bodyText || '',
          senderName: m.fromName || '',
          senderEmail: m.fromAddress || '',
          replyToEmail: m.replyToAddress || '',
          attachments: m.attachments || [],
          uid: m.uid,
          groupWarning: m.groupWarning || '',
          spreadsheetNotice: draft.spreadsheetNotice || ''
        });
      } catch (err) {
        showToast('Taslak üretilemedi: ' + err.message, true);
      }
    });
  }

  function openEmailDraftModal(ctx) {
    state.draftModalContext = ctx;
    byId('emToInput').value = ctx.to || '';
    byId('emSubjectInput').value = ctx.subject || '';
    byId('emBodyInput').value = ctx.body || '';
    if (byId('emFillName')) byId('emFillName').value = '';
    if (byId('emFillNo')) byId('emFillNo').value = '';
    if (byId('emToneSelect')) byId('emToneSelect').value = 'ogrenci';

    const gBanner = byId('emGroupGuardBanner');
    if (ctx.groupWarning) { gBanner.textContent = ctx.groupWarning; gBanner.style.display = 'block'; }
    else { gBanner.style.display = 'none'; }

    const sNotice = byId('emSpreadsheetNotice');
    if (ctx.spreadsheetNotice) { sNotice.textContent = '🛡️ ' + ctx.spreadsheetNotice; sNotice.style.display = 'block'; }
    else { sNotice.style.display = 'none'; }

    byId('emailModalBackdrop').classList.add('open');
  }

  function closeEmailModal() {
    byId('emailModalBackdrop')?.classList.remove('open');
  }

  async function regenerateEmailDraftInModal() {
    const ctx = state.draftModalContext || {};
    const tone = byId('emToneSelect')?.value || 'ogrenci';
    showToast('🤖 Seçilen üslupla yeniden yazılıyor...');
    try {
      const draft = await invokeHost('draftEmail', {
        uid: ctx.uid || '',
        subject: byId('emSubjectInput')?.value || ctx.subject || '',
        message: ctx.incomingMessage || byId('emBodyInput')?.value || '',
        senderName: ctx.senderName || '',
        senderEmail: ctx.senderEmail || '',
        replyToEmail: ctx.replyToEmail || '',
        tone,
        existingAnswer: ctx.existingAnswer || '',
        attachments: ctx.attachments || []
      });
      if (draft.subject) byId('emSubjectInput').value = draft.subject;
      if (draft.body) byId('emBodyInput').value = draft.body;
      showToast('✓ Taslak güncellendi.');
    } catch (err) {
      showToast(err.message, true);
    }
  }

  function applyLocalFillToDraftModal() {
    let body = byId('emBodyInput').value || '';
    const nm = byId('emFillName').value.trim();
    const no = byId('emFillNo').value.trim();
    if (nm) body = body.replace(/\[AD_SOYAD(?:_\d+)?\]/g, nm);
    if (no) body = body.replace(/\[OGRENCI_NO(?:_\d+)?\]/g, no);
    byId('emBodyInput').value = body;
    showToast('Yerel bilgiler taslağa yerleştirildi.');
  }

  async function copyDraftFromModalGuarded() {
    const text = `Konu: ${byId('emSubjectInput').value}\n\n${byId('emBodyInput').value}`;
    const res = await invokeHost('copyText', { text, enforceGuard: true });
    if (res.blocked) showToast('⛔ ' + res.message, true);
    else showToast('✓ Yanıt metni panoya kopyalandı.');
  }

  async function saveGmailDraftAndOpenWebmail() {
    const ctx = state.draftModalContext || {};
    const to = byId('emToInput').value.trim();
    const subject = byId('emSubjectInput').value.trim();
    const body = byId('emBodyInput').value.trim();
    if (!body) return showToast('Taslak metni boş olamaz.', true);

    showToast('📝 Gmail Taslağı kurumsal imzanızla kaydediliyor...');
    try {
      const res = await invokeHost('createGmailDraft', {
        to,
        subject,
        body,
        threadId: ctx.threadId || '',
        inReplyTo: ctx.inReplyTo || '',
        openWebmail: true
      });
      if (res.success) {
        showToast('✓ ' + res.message);
        closeEmailModal();
      } else {
        showToast(res.message || 'Taslak kaydedilemedi.', true);
      }
    } catch (err) {
      showToast('Taslak hatası: ' + err.message, true);
    }
  }

  // =========================================================================
  // 4 Official Student Affairs Calculators (Turkish Comma Decimal Safe)
  // =========================================================================
  function parseTrNumber(val, fallback = 0) {
    const clean = String(val ?? '').trim().replace(/\s+/g, '').replace(',', '.');
    if (!clean) return fallback;
    const n = Number(clean);
    return Number.isFinite(n) ? n : fallback;
  }

  function getCurrentAcademicYear() {
    const now = new Date();
    return now.getMonth() >= 8 ? now.getFullYear() : now.getFullYear() - 1;
  }

  async function runCalcAzami() {
    try {
      const res = await invokeHost('calculateAzamiSure', {
        normalYears: parseTrNumber(byId('cAzNormal').value, 4),
        entryYear: parseTrNumber(byId('cAzEntry').value, 2019),
        currentAcademicYear: getCurrentAcademicYear(),
        prepYearsSpent: parseTrNumber(byId('cAzPrep').value, 0),
        frozenSemesters: parseTrNumber(byId('cAzFrozen').value, 0),
        remainingFailedCourses: parseTrNumber(byId('cAzFailed').value, 0)
      });
      renderCalcResult('calcAzamiResult', res);
    } catch (err) {
      showToast('Hesaplama hatası: ' + err.message, true);
    }
  }

  async function runCalcBurs() {
    try {
      const res = await invokeHost('calculateBurs', {
        scholarshipType: byId('cBuType').value,
        normalYears: parseTrNumber(byId('cBuNormal').value, 4),
        completedProgramYears: parseTrNumber(byId('cBuCompleted').value, 2),
        prepYearsSpent: parseTrNumber(byId('cBuPrep').value, 0),
        hasDisciplinaryPenalty: byId('cBuDisc').checked,
        isFrozenSemester: byId('cBuFrozen').checked,
        isCapOrYandal: byId('cBuCap').checked
      });
      renderCalcResult('calcBursResult', res);
    } catch (err) {
      showToast('Hesaplama hatası: ' + err.message, true);
    }
  }

  async function runCalcYatay() {
    try {
      const res = await invokeHost('calculateYatayGecis', {
        transferType: byId('cYgType').value,
        currentSemester: parseTrNumber(byId('cYgSem').value, 3),
        totalProgramSemesters: parseTrNumber(byId('cYgTotalSem')?.value, 8),
        gano4: parseTrNumber(byId('cYgGano').value, 3.0),
        studentYksScore: parseTrNumber(byId('cYgYks').value, 0),
        targetBaseScore: parseTrNumber(byId('cYgBase').value, 0),
        usedEkMadde1Before: byId('cYgUsedBefore').checked,
        hasDisciplinaryPenalty: byId('cYgDisc').checked
      });
      renderCalcResult('calcYatayResult', res);
    } catch (err) {
      showToast('Hesaplama hatası: ' + err.message, true);
    }
  }

  async function runCalcYok() {
    try {
      const res = await invokeHost('convertYokGrade', {
        direction: byId('cYokDir').value,
        value: parseTrNumber(byId('cYokVal').value, 3.0)
      });
      renderCalcResult('calcYokResult', res);
    } catch (err) {
      showToast('Dönüşüm hatası: ' + err.message, true);
    }
  }

  function renderCalcResult(boxId, res) {
    const box = byId(boxId);
    if (!box || !res) return;
    const badgeCls = res.verdictBadge === 'Uygun' ? 'ok' : res.verdictBadge === 'Koşullu' ? 'warn' : res.verdictBadge === 'Uygun Değil' ? 'bad' : 'info';
    const kvHtml = (res.breakdown || []).map((kv) => `<li><span>${escapeHtml(kv.key)}</span><strong>${escapeHtml(kv.value)}</strong></li>`).join('');
    box.style.display = 'block';
    box.innerHTML = `
      <span class="calc-verdict ${badgeCls}">${escapeHtml(res.verdictBadge)}</span>
      <div style="font-weight:700;margin-bottom:6px;">${escapeHtml(res.summaryTitle)}</div>
      <div>${renderMarkdownWithClickableCitations(res.explanationMarkdown || '', [])}</div>
      <ul class="calc-kv-list">${kvHtml}</ul>
      <div style="margin-top:8px;display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap;">
        <small style="color:var(--fsm-muted);">Dayanak: ${escapeHtml(res.legalBasis || '')}</small>
        <button type="button" class="btn btn-outline btn-xs calc-copy-btn">📋 Sonucu Kopyala</button>
      </div>
    `;
    box.querySelector('.calc-copy-btn')?.addEventListener('click', async () => {
      const txt = `${res.calculatorName}\nKarar: ${res.summaryTitle}\n\n${stripMarkdownForEmail(res.explanationMarkdown || '')}\nDayanak: ${res.legalBasis}`;
      await invokeHost('copyText', { text: txt, enforceGuard: false });
      showToast('Hesaplama sonucu kopyalandı.');
    });
  }

  // =========================================================================
  // Right Rail (FSMVÜ-Prioritized Announcements + Local TSİ Upcoming Dates)
  // =========================================================================
  function getLocalTodayIso() {
    const d = new Date();
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, '0');
    const day = String(d.getDate()).padStart(2, '0');
    return `${y}-${m}-${day}`;
  }

  function diffDaysLocal(targetIso, baseIso) {
    const t = new Date(`${targetIso}T00:00:00`);
    const b = new Date(`${baseIso}T00:00:00`);
    return Math.round((t.getTime() - b.getTime()) / 86400000);
  }

  function renderRightRail() {
    const datesBox = byId('railUpcomingDates');
    const cal = state.bootstrap?.calendar?.events || [];
    const today = getLocalTodayIso();
    const upcoming = cal.filter((e) => (e.end_date || e.start_date || '') >= today).slice(0, 4);

    if (datesBox) {
      datesBox.innerHTML = upcoming.map((ev) => {
        const diffDays = diffDaysLocal(ev.start_date || today, today);
        const tag = diffDays <= 0 ? 'Devam Ediyor' : `${diffDays} gün kaldı`;
        return `<div class="rail-date-item"><div class="rail-date-dt">${escapeHtml(ev.display_date)}</div><div class="rail-date-t">${escapeHtml(ev.title)}</div><div class="rail-date-sub">${tag}</div></div>`;
      }).join('');
    }

    const annsBox = byId('railLatestAnns');
    const allAnns = state.bootstrap?.announcements || [];
    const fsmFirst = [
      ...allAnns.filter((a) => a.sourceBoard === 'Öğrenci İşleri' || a.sourceBoard === 'FSMVÜ Genel'),
      ...allAnns.filter((a) => a.sourceBoard !== 'Öğrenci İşleri' && a.sourceBoard !== 'FSMVÜ Genel')
    ].slice(0, 4);

    if (annsBox) {
      annsBox.innerHTML = fsmFirst.map((a) => `
        <div class="rail-date-item clickable" data-ann-id="${escapeHtml(a.id)}">
          <div class="rail-date-dt">${escapeHtml(a.dateDisplay)} · ${escapeHtml(a.sourceBoard)}</div>
          <div class="rail-date-t">${escapeHtml(a.title)}</div>
        </div>`).join('');
      annsBox.querySelectorAll('.rail-date-item').forEach((el) => {
        el.addEventListener('click', () => {
          const item = allAnns.find((x) => x.id === el.dataset.annId);
          if (item) openAnnouncementDrawer(item);
        });
      });
    }
  }

  // =========================================================================
  // Announcements (Sandboxed Iframe Rendering), Library, Calendar, Drive
  // =========================================================================
  async function handleManualSyncAnnouncements() {
    showToast('🔄 Yükseköğretim duyuruları taranıyor...');
    try {
      const r = await invokeHost('syncAnnouncements');
      if (r.bootstrap) applyBootstrap(r.bootstrap, false);
      showToast(r.message || 'Duyurular güncellendi.');
    } catch (err) {
      showToast(err.message, true);
    }
  }

  function renderAnnouncementsView() {
    const items = state.bootstrap?.announcements || [];
    setText('annSyncMeta', `Son güncelleme: ${state.bootstrap?.announcementsLastSync || 'Henüz yok'} · ${items.length} doğrulanmış yükseköğretim duyurusu.`);

    const boards = ['Tümü', 'Öğrenci İşleri', 'FSMVÜ Genel', 'YÖK', 'Resmî Gazete'];
    const pills = byId('annBoardPills');
    if (pills) {
      pills.innerHTML = boards.map((b) => `<button type="button" class="cat-pill ${state.annBoard === b ? 'active' : ''}" data-b="${escapeHtml(b)}">${escapeHtml(b)}</button>`).join('');
      pills.querySelectorAll('.cat-pill').forEach((btn) => btn.addEventListener('click', () => { state.annBoard = btn.dataset.b; renderAnnouncementsView(); }));
    }

    const q = (byId('annSearchInput')?.value || '').trim().toLocaleLowerCase('tr-TR');
    const filtered = items.filter((a) => {
      if (state.annBoard !== 'Tümü' && a.sourceBoard !== state.annBoard) return false;
      if (!q) return true;
      return `${a.title} ${a.summary} ${a.sourceBoard}`.toLocaleLowerCase('tr-TR').includes(q);
    });

    const grid = byId('annGrid');
    if (!grid) return;
    grid.innerHTML = filtered.map((a) => `
      <article class="ann-card">
        <div class="ann-card-top">
          <span class="cat-badge">${escapeHtml(a.sourceBoard)}</span>
          <span class="ann-date">${escapeHtml(a.dateDisplay)}</span>
        </div>
        <h4>${escapeHtml(a.title)}</h4>
        <p>${escapeHtml(truncateAtWord(a.summary || '', 190))}</p>
        <div class="btn-group-wrap">
          <button type="button" class="btn btn-teal btn-sm ann-open" data-id="${escapeHtml(a.id)}">Duyuruyu Oku</button>
          <button type="button" class="btn btn-outline btn-sm ann-ask" data-id="${escapeHtml(a.id)}">Asistana Sor</button>
          ${a.url ? `<button type="button" class="btn btn-outline btn-icon-sm ann-ext" data-url="${escapeHtml(a.url)}" title="Resmî sayfada aç">↗</button>` : ''}
        </div>
      </article>`).join('') || `<div class="empty-state-box"><p>Bu filtrede duyuru bulunamadı.</p></div>`;

    grid.querySelectorAll('.ann-open').forEach((btn) => btn.addEventListener('click', () => {
      const item = items.find((x) => x.id === btn.dataset.id);
      if (item) openAnnouncementDrawer(item);
    }));
    grid.querySelectorAll('.ann-ask').forEach((btn) => btn.addEventListener('click', () => {
      const item = items.find((x) => x.id === btn.dataset.id);
      if (!item) return;
      switchTab('asistan');
      byId('chatInput').value = `"${item.title}" duyurusu hakkında önemli noktaları özetler misin?`;
      sendChatQuestion();
    }));
    grid.querySelectorAll('.ann-ext').forEach((btn) => btn.addEventListener('click', () => invokeHost('openUrl', { url: btn.dataset.url })));
  }

  function wrapAnnouncementHtmlSandboxed(item) {
    const bg = state.darkMode ? '#10222E' : '#FFFFFF';
    const fg = state.darkMode ? '#E8F2F7' : '#02141C';
    const border = state.darkMode ? '#1F3A4D' : '#D5E2E8';
    const thBg = state.darkMode ? '#163547' : '#EDF4F7';
    const linkCol = state.darkMode ? '#5BD4F0' : '#006580';

    const bodyHtml = item.htmlContent
      ? item.htmlContent
      : `<p>${escapeHtml(item.content || item.summary || '').replace(/\n/g, '<br/>')}</p>`;

    const pdfLinksHtml = (item.pdfLinks || []).length > 0
      ? `<div class="ann-pdfs"><strong>Ekli Resmî PDF Belgeleri:</strong><ul>${item.pdfLinks.map((u) => {
          const clean = String(u || '').trim();
          const lbl = clean.split('/').pop() || 'PDF Belgesi';
          return `<li><a href="${escapeHtml(clean)}" target="_blank" rel="noopener noreferrer">📄 ${escapeHtml(decodeURIComponentSafe(lbl))}</a></li>`;
        }).join('')}</ul></div>`
      : '';

    return `<!DOCTYPE html>
<html lang="tr">
<head>
<meta charset="UTF-8" />
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src https: http:;" />
<style>
  body { margin: 22px 26px; font-family: 'Inter', 'Segoe UI', sans-serif; font-size: 14px; line-height: 1.7; color: ${fg}; background: ${bg}; word-break: break-word; }
  h1,h2,h3,h4 { color: ${linkCol}; margin: 14px 0 8px; }
  a { color: ${linkCol}; font-weight: 600; }
  img { max-width: 100%; height: auto; border-radius: 8px; }
  table { width: 100%; border-collapse: collapse; margin: 12px 0; font-size: 13px; }
  th, td { border: 1px solid ${border}; padding: 8px 10px; text-align: left; }
  th { background: ${thBg}; }
  .ann-pdfs { margin-top: 18px; padding: 12px 14px; border: 1px solid ${border}; border-radius: 10px; background: ${thBg}; }
  .ann-pdfs ul { margin: 6px 0 0; padding-left: 18px; }
</style>
</head>
<body>${bodyHtml}${pdfLinksHtml}</body>
</html>`;
  }

  function openAnnouncementDrawer(item) {
    state.drawerCurrentDocId = '';
    state.drawerCurrentUrl = item.url || '';
    setText('drawerCategory', `${item.sourceBoard} · ${item.dateDisplay}`);
    setText('drawerTitle', item.title);
    byId('drawerPdfFrame').style.display = 'none';
    byId('drawerTextContent').style.display = 'none';
    byId('drawerRichHtml').style.display = 'none';

    const annFrame = byId('drawerAnnFrame');
    if (annFrame) {
      annFrame.style.display = 'block';
      annFrame.srcdoc = wrapAnnouncementHtmlSandboxed(item);
    }

    byId('drawerOpenExternalBtn').style.display = 'none';
    byId('drawerOpenUrlBtn').style.display = item.url ? 'inline-flex' : 'none';
    byId('docDrawerBackdrop').classList.add('open');
  }

  function renderLibraryView() {
    const docs = state.bootstrap?.documents || [];
    const cats = ['Tümü', ...Array.from(new Set(docs.map((d) => d.category)))];
    const pills = byId('libCategoryPills');
    if (pills) {
      pills.innerHTML = cats.map((c) => `<button type="button" class="cat-pill ${state.libCategory === c ? 'active' : ''}" data-c="${escapeHtml(c)}">${escapeHtml(c)}</button>`).join('');
      pills.querySelectorAll('.cat-pill').forEach((btn) => btn.addEventListener('click', () => { state.libCategory = btn.dataset.c; renderLibraryView(); }));
    }

    const q = (byId('libSearchInput')?.value || '').trim().toLocaleLowerCase('tr-TR');
    const filtered = docs.filter((d) => {
      if (state.libCategory !== 'Tümü' && d.category !== state.libCategory) return false;
      if (!q) return true;
      return `${d.title} ${d.category} ${d.summary}`.toLocaleLowerCase('tr-TR').includes(q);
    });

    const grid = byId('libraryDocGrid');
    if (!grid) return;
    grid.innerHTML = filtered.map((d) => `
      <article class="doc-card">
        <div class="doc-card-top">
          <span class="cat-badge">${escapeHtml(d.normLevel || d.category)}</span>
          <span class="type-pill">${escapeHtml(d.fileType)}</span>
        </div>
        <h4>${escapeHtml(d.title)}</h4>
        <p>${escapeHtml(truncateAtWord(d.summary || '', 175))}</p>
        <div class="doc-card-meta">${d.pageCount || 1} sayfa · ${Math.max(1, Math.round((d.sizeBytes || 0) / 1024))} KB</div>
        <div class="doc-card-actions">
          <button type="button" class="btn btn-teal btn-sm doc-open-btn" data-id="${escapeHtml(d.id)}">Belgeyi Aç</button>
          <button type="button" class="btn btn-outline btn-icon-sm doc-ext-btn" data-id="${escapeHtml(d.id)}" title="Dış programda aç">📂</button>
          ${d.sourceUrl ? `<button type="button" class="btn btn-outline btn-icon-sm doc-url-btn" data-url="${escapeHtml(d.sourceUrl)}" title="Resmî link">↗</button>` : ''}
        </div>
      </article>`).join('') || `<div class="empty-state-box"><p>Aradığınız kritere uygun belge bulunamadı.</p></div>`;

    grid.querySelectorAll('.doc-open-btn').forEach((btn) => btn.addEventListener('click', () => openLibraryDoc(btn.dataset.id)));
    grid.querySelectorAll('.doc-ext-btn').forEach((btn) => btn.addEventListener('click', () => invokeHost('openDocumentExternal', { docId: btn.dataset.id })));
    grid.querySelectorAll('.doc-url-btn').forEach((btn) => btn.addEventListener('click', () => invokeHost('openUrl', { url: btn.dataset.url })));
  }

  async function handleLibrarySearch() {
    renderLibraryView();
    const q = (byId('libSearchInput')?.value || '').trim();
    const banner = byId('libLiveSearchBanner');
    if (q.length < 3) { banner.style.display = 'none'; return; }
    try {
      const hits = await invokeHost('search', { query: q });
      if (!hits || hits.length === 0) { banner.style.display = 'none'; return; }
      banner.style.display = 'block';
      banner.innerHTML = `<strong>🔍 "${escapeHtml(q)}" için ${hits.length} canlı mevzuat/takvim eşleşmesi:</strong> ` +
        hits.slice(0, 4).map((h) => `<button type="button" class="inline-cite-btn" data-docid="${escapeHtml(h.docId)}" data-kind="${escapeHtml(h.kind)}">${escapeHtml(h.title)}</button>`).join(' ');
      banner.querySelectorAll('.inline-cite-btn').forEach((b) => b.addEventListener('click', () => {
        if (b.dataset.kind === 'calendar') switchTab('takvim');
        else openLibraryDoc(b.dataset.docid);
      }));
    } catch { banner.style.display = 'none'; }
  }

  async function openLibraryDoc(docId) {
    const doc = (state.bootstrap?.documents || []).find((d) => d.id === docId);
    if (!doc) return;
    state.drawerCurrentDocId = doc.id;
    state.drawerCurrentUrl = doc.sourceUrl || '';
    setText('drawerCategory', `${doc.normLevel || doc.category} · ${doc.fileType}`);
    setText('drawerTitle', doc.title);

    const pdfFrame = byId('drawerPdfFrame');
    const annFrame = byId('drawerAnnFrame');
    const rich = byId('drawerRichHtml');
    const txt = byId('drawerTextContent');
    rich.style.display = 'none';
    if (annFrame) annFrame.style.display = 'none';

    if (doc.fileType === 'PDF' && doc.relativePath) {
      txt.style.display = 'none';
      pdfFrame.style.display = 'block';
      const host = doc.isUserAdded ? 'https://kullanici.fsmvu.local' : 'https://kaynaklar.fsmvu.local';
      pdfFrame.src = `${host}/${encodeURI(doc.relativePath)}`;
    } else {
      pdfFrame.style.display = 'none';
      txt.style.display = 'block';
      txt.textContent = 'Yükleniyor...';
      try {
        const r = await invokeHost('readDocument', { docId: doc.id });
        txt.textContent = r.content || '';
      } catch (err) {
        txt.textContent = 'Belge okunamadı: ' + err.message;
      }
    }

    byId('drawerOpenExternalBtn').style.display = 'inline-flex';
    byId('drawerOpenUrlBtn').style.display = doc.sourceUrl ? 'inline-flex' : 'none';
    byId('docDrawerBackdrop').classList.add('open');
  }

  function closeDrawer() {
    byId('docDrawerBackdrop')?.classList.remove('open');
    const frame = byId('drawerPdfFrame');
    if (frame) frame.src = 'about:blank';
    const annFrame = byId('drawerAnnFrame');
    if (annFrame) annFrame.srcdoc = '';
  }

  function renderCalendarView() {
    const cal = state.bootstrap?.calendar;
    if (!cal) return;
    setText('calMetaLine', `Senato Kararı: ${cal.senate_decision || '30/07/2026-243/01'} · ${cal.events?.length || 0} resmî kayıt`);

    const periods = ['Tümü', ...Array.from(new Set((cal.events || []).map((e) => e.period)))];
    const pills = byId('calPeriodPills');
    if (pills) {
      pills.innerHTML = periods.map((p) => `<button type="button" class="cat-pill ${state.calPeriod === p ? 'active' : ''}" data-p="${escapeHtml(p)}">${escapeHtml(p)}</button>`).join('');
      pills.querySelectorAll('.cat-pill').forEach((btn) => btn.addEventListener('click', () => { state.calPeriod = btn.dataset.p; renderCalendarView(); }));
    }

    const showPast = byId('calShowPastToggle')?.checked === true;
    const levelF = byId('calLevelSelect')?.value || 'all';
    const audF = byId('calAudienceSelect')?.value || 'all';
    const q = (byId('calSearchInput')?.value || '').trim().toLocaleLowerCase('tr-TR');
    const today = getLocalTodayIso();

    const rows = (cal.events || []).filter((e) => {
      if (!showPast && (e.end_date || e.start_date || '') < today) return false;
      if (state.calPeriod !== 'Tümü' && e.period !== state.calPeriod) return false;
      const tLow = `${e.title} ${e.category} ${e.period}`.toLocaleLowerCase('tr-TR');

      if (levelF === 'hazirlik' && !tLow.includes('hazırlık') && !tLow.includes('ingilizce') && !tLow.includes('arapça') && !tLow.includes('yabancı dil')) return false;
      if (levelF === 'lisansustu' && !tLow.includes('lisansüstü') && !tLow.includes('enstitü') && !tLow.includes('tez') && !tLow.includes('doktora')) return false;
      if (levelF === 'lisans' && (tLow.includes('lisansüstü') || tLow.includes('doktora') || tLow.includes('enstitü') || tLow.includes('tez') || tLow.includes('hazırlık'))) return false;

      const isOidbInternal = /üst yazı|öidb|imzalı sınav|teslim|komisyon|notların ilan|danışman.*onay/i.test(e.title);
      if (audF === 'oidb' && !isOidbInternal) return false;
      if (audF === 'ogrenci' && isOidbInternal) return false;

      if (q && !tLow.includes(q) && !(e.display_date || '').toLocaleLowerCase('tr-TR').includes(q)) return false;
      return true;
    });

    const tbody = byId('calTableBody');
    if (!tbody) return;
    tbody.innerHTML = rows.map((e) => {
      const endDt = e.end_date || e.start_date;
      let statusHtml = '';
      if (endDt < today) statusHtml = '<span class="st-pill past">Tamamlandı</span>';
      else if (e.start_date <= today) statusHtml = '<span class="st-pill active">Devam Ediyor</span>';
      else {
        const days = diffDaysLocal(e.start_date, today);
        statusHtml = `<span class="st-pill soon">${days} gün kaldı</span>`;
      }
      return `<tr><td><strong>${escapeHtml(e.display_date)}</strong></td><td>${escapeHtml(e.title)}</td><td>${escapeHtml(e.period)}</td><td>${statusHtml}</td><td><button type="button" class="btn btn-outline btn-xs ics-one" data-id="${escapeHtml(e.id)}">Takvime Ekle</button></td></tr>`;
    }).join('') || `<tr><td colspan="5" style="text-align:center;padding:24px;">Filtreye uygun takvim kaydı bulunamadı.</td></tr>`;

    tbody.querySelectorAll('.ics-one').forEach((btn) => btn.addEventListener('click', () => {
      const ev = (cal.events || []).find((x) => x.id === btn.dataset.id);
      if (ev) invokeHost('saveIcsFile', { content: buildIcs([ev]), fileName: `FSMVU_${ev.start_date}.ics` });
    }));
  }

  function exportFullCalendarIcs() {
    const events = state.bootstrap?.calendar?.events || [];
    invokeHost('saveIcsFile', { content: buildIcs(events), fileName: 'FSMVU_Akademik_Takvim_2026_2027.ics' });
  }

  function addDaysIso(isoStr, days) {
    const base = new Date(`${isoStr}T12:00:00Z`);
    if (Number.isNaN(base.getTime())) return isoStr.replace(/-/g, '');
    base.setUTCDate(base.getUTCDate() + days);
    const y = base.getUTCFullYear();
    const m = String(base.getUTCMonth() + 1).padStart(2, '0');
    const d = String(base.getUTCDate()).padStart(2, '0');
    return `${y}${m}${d}`;
  }

  function escapeIcsText(s) {
    return String(s ?? '')
      .replace(/\\/g, '\\\\')
      .replace(/\r?\n/g, '\\n')
      .replace(/;/g, '\\;')
      .replace(/,/g, '\\,');
  }

  function buildIcs(events) {
    const dtStamp = new Date().toISOString().replace(/[-:]/g, '').replace(/\.\d{3}Z$/, 'Z');
    const lines = ['BEGIN:VCALENDAR', 'VERSION:2.0', 'PRODID:-//FSMVU OIDB//Mevzuat Asistani//TR'];
    events.forEach((e) => {
      const sIso = e.start_date || '2026-09-01';
      const eIso = e.end_date || sIso;
      const sVal = sIso.replace(/-/g, '');
      // RFC 5545 Section 3.6.1: DATE DTEND is non-inclusive, so add 1 day
      const endVal = addDaysIso(eIso, 1);
      lines.push(
        'BEGIN:VEVENT',
        `UID:${e.id}@fsm.edu.tr`,
        `DTSTAMP:${dtStamp}`,
        `DTSTART;VALUE=DATE:${sVal}`,
        `DTEND;VALUE=DATE:${endVal}`,
        `SUMMARY:${escapeIcsText(e.title || '')}`,
        'END:VEVENT'
      );
    });
    lines.push('END:VCALENDAR');
    return lines.join('\r\n');
  }

  function renderSourcesView() {
    const s = state.bootstrap?.settings || {};
    setText('driveSyncStatusText', s.oAuthConnected
      ? `🟢 Bağlı (${s.oAuthUserEmail}) · Son Ortak Drive Eşitlemesi: ${s.sharedDriveLastSyncAt || 'Hazır'}`
      : '⚪ Ortak Drive eşitlemesi için E-Posta Merkezi sekmesinden veya üst bildirimden @fsm.edu.tr ile giriş yapın.');

    const userDocs = (state.bootstrap?.documents || []).filter((d) => d.isUserAdded);
    setText('userDocsCount', userDocs.length);
    const list = byId('userDocsList');
    if (!list) return;
    list.innerHTML = userDocs.map((d) => `
      <div class="user-doc-row">
        <div><strong>${escapeHtml(d.title)}</strong><div class="field-hint">${escapeHtml(d.category)} · ${escapeHtml(d.fileType)}</div></div>
        <div class="btn-group-wrap">
          <button type="button" class="btn btn-outline btn-xs udoc-open" data-id="${escapeHtml(d.id)}">Aç</button>
          <button type="button" class="btn btn-outline btn-xs udoc-del" data-id="${escapeHtml(d.id)}">Sil</button>
        </div>
      </div>`).join('') || '<div class="field-hint">Yerel eklenmiş belge yok (tüm resmî mevzuat yerleşik ve Ortak Drive ile yönetilir).</div>';

    list.querySelectorAll('.udoc-open').forEach((b) => b.addEventListener('click', () => openLibraryDoc(b.dataset.id)));
    list.querySelectorAll('.udoc-del').forEach((b) => b.addEventListener('click', async () => {
      const r = await invokeHost('deleteUserDoc', { docId: b.dataset.id });
      if (r.bootstrap) applyBootstrap(r.bootstrap, false);
      showToast('Yerel belge silindi.');
    }));
  }

  function bindDropZone() {
    const dz = byId('fileDropZone');
    if (!dz) return;
    ['dragenter', 'dragover'].forEach((ev) => dz.addEventListener(ev, (e) => { e.preventDefault(); dz.classList.add('dragover'); }));
    ['dragleave', 'drop'].forEach((ev) => dz.addEventListener(ev, (e) => { e.preventDefault(); dz.classList.remove('dragover'); }));
    dz.addEventListener('drop', async (e) => {
      const files = Array.from(e.dataTransfer?.files || []);
      if (files.length === 0) return;
      try {
        const encoded = await Promise.all(files.map((f) => new Promise((res) => {
          const fr = new FileReader();
          fr.onload = () => res({ name: f.name, base64: String(fr.result).split(',')[1] || '' });
          fr.readAsDataURL(f);
        })));
        const r = await invokeHost('importDroppedFiles', { category: byId('importCategoryInput')?.value || 'Yönergeler', files: encoded });
        handleImportFeedback(r);
      } catch (err) {
        showToast('Sürükle-bırak hatası: ' + err.message, true);
      }
    });
  }

  function handleImportFeedback(r) {
    if (r.bootstrap) applyBootstrap(r.bootstrap, false);
    const fb = byId('srcImportFeedback');
    if (fb && r.result) {
      fb.style.display = 'block';
      fb.textContent = `${r.result.importedCount} belge tarandı (${r.result.totalChunksAdded} parça). ${(r.result.warnings || []).join(' ')}`;
    }
    showToast('Belge içe aktarma tamamlandı.');
  }

  // =========================================================================
  // External KVKK Masker
  // =========================================================================
  async function runExternalKvkkMask(explicitExtraTerm = '') {
    const text = byId('kvkkInput')?.value || '';
    if (!text.trim()) return showToast('Gizlenecek metni yapıştırın.', true);
    const useLegacyXxxxx = byId('kvkkModeSelect')?.value === 'xxxxx';
    const extraTerm = explicitExtraTerm || (byId('kvkkCustomWordInput')?.value.trim() || '');
    try {
      const res = await invokeHost('kvkkMask', { text, useLegacyXxxxx, extraTerm });
      byId('kvkkOutput').value = res.maskedText || '';
      byId('kvkkMaskedReplyInput').value = res.maskedText || '';
      state.kvkkLastVault = res.vault || {};
      setText('kvkkStats', `🛡️ ${res.maskedItemCount || 0} bilgi yerelde gizlendi (${(res.categoriesDetected || []).join(', ') || 'Temiz'}).`);
      renderKvkkVaultFields();
    } catch (err) {
      showToast(err.message, true);
    }
  }

  function renderKvkkVaultFields() {
    const grid = byId('kvkkVaultFields');
    if (!grid) return;
    const entries = Object.entries(state.kvkkLastVault || {});
    if (entries.length === 0) {
      grid.innerHTML = '<div class="field-hint">Henüz geçici bellekte gizlenmiş veri yok. Yukarıdan metin gizlediğinizde alanlar burada oluşur.</div>';
      return;
    }
    grid.innerHTML = entries.map(([token, val]) => `
      <div class="form-row" style="margin:0;">
        <label class="form-label">${escapeHtml(token)}</label>
        <input type="text" class="input-field input-sm kvkk-vault-inp" data-token="${escapeHtml(token)}" value="${escapeHtml(val)}" />
      </div>`).join('');
  }

  async function runExternalKvkkRestore() {
    const masked = byId('kvkkMaskedReplyInput')?.value || '';
    const overrides = {};
    document.querySelectorAll('.kvkk-vault-inp').forEach((inp) => { overrides[inp.dataset.token] = inp.value; });
    try {
      const res = await invokeHost('kvkkUnmask', { text: masked, overrides });
      byId('kvkkRestoredOutput').value = res.text || '';
      if (res.guard && !res.guard.isClean) showToast('⚠️ ' + res.guard.warningMessage, true);
      else showToast('✓ Gerçek veriler yerelde başarıyla yerleştirildi.');
    } catch (err) {
      showToast(err.message, true);
    }
  }

  // =========================================================================
  // Settings, Verified Updater & Visual Corporate Signature Studio
  // =========================================================================
  function populateSettingsForm(s, force = false) {
    if (force || !state.settingsDirty) {
      if (byId('setAiProvider')) byId('setAiProvider').value = s.aiProvider || 'gemini';
      if (byId('setGeminiPreset')) byId('setGeminiPreset').value = s.geminiModel || 'gemini-3.5-flash-lite';
      if (byId('setFallbackGeminiPreset')) byId('setFallbackGeminiPreset').value = s.fallbackGeminiModel || 'gemini-4-hydrogen';
      if (byId('setAutoSyncAnn')) byId('setAutoSyncAnn').checked = s.autoSyncAnnouncements !== false;
      if (byId('setAutoCheckUpdates')) byId('setAutoCheckUpdates').checked = s.autoCheckUpdates !== false;
      if (byId('setMinimizeToTray')) byId('setMinimizeToTray').checked = s.minimizeToTrayOnClose !== false;
      toggleProviderSettingsVisibility();
    }
    setText('setApiKeyStatus', s.apiKeyStatusLabel || 'Kurumsal veya kişisel anahtar tanımlı değil');
    setText('updateCheckStatusText', `Sürüm ${s.visibleVersion || '1.0.0'} (${s.buildTimestampFormatted || ''})`);

    if (force || !state.sigDirty) {
      const sp = s.staffSignature || {};
      state.sigUseImage = !!sp.useImageSignature;
      state.sigImageFileName = sp.imageFileName || '';

      if (byId('sigProfFullName')) byId('sigProfFullName').value = sp.fullName || s.oAuthUserName || '';
      if (byId('sigProfTitle')) byId('sigProfTitle').value = sp.title || 'Öğrenci İşleri Büro Görevlisi';
      if (byId('sigProfDept')) byId('sigProfDept').value = sp.department || 'Öğrenci İşleri Direktörlüğü';
      if (byId('sigProfCampus')) byId('sigProfCampus').value = sp.campus || 'Haliç Yerleşkesi';
      if (byId('sigProfPhone')) byId('sigProfPhone').value = sp.phone || '0212 521 81 00';
      if (byId('sigProfExt')) byId('sigProfExt').value = sp.extension || '';
      if (byId('sigProfEmail')) byId('sigProfEmail').value = sp.email || s.oAuthUserEmail || '';

      setSignatureMode(state.sigUseImage, false);
    }
  }

  function setSignatureMode(useImage, triggerPreview = true) {
    state.sigUseImage = !!useImage;
    byId('sigModeTemplateBtn')?.classList.toggle('active', !state.sigUseImage);
    byId('sigModeImageBtn')?.classList.toggle('active', state.sigUseImage);
    const tplWrap = byId('sigTemplateFieldsWrap');
    const imgWrap = byId('sigImageUploadWrap');
    if (tplWrap) tplWrap.style.display = state.sigUseImage ? 'none' : 'block';
    if (imgWrap) imgWrap.style.display = state.sigUseImage ? 'block' : 'none';
    updateSignatureImageUi();
    if (triggerPreview) refreshCorporateSignaturePreview();
    else refreshCorporateSignaturePreview();
  }

  function updateSignatureImageUi() {
    const lbl = byId('sigImgFileLabel');
    const clr = byId('clearSigImgBtn');
    if (state.sigImageFileName) {
      if (lbl) lbl.textContent = `✓ Seçili görsel: ${state.sigImageFileName}`;
      if (clr) clr.style.display = 'inline-flex';
    } else {
      if (lbl) lbl.textContent = 'Henüz imza görseli seçilmedi.';
      if (clr) clr.style.display = 'none';
    }
  }

  async function handlePickSignatureImage() {
    try {
      const r = await invokeHost('pickSignatureImage');
      if (r.cancelled) return;
      if (r.ok && r.savedFileName) {
        state.sigDirty = true;
        state.sigImageFileName = r.savedFileName;
        state.sigUseImage = true;
        setSignatureMode(true, true);
        showToast('✓ İmza görseli yüklendi. Kaydetmeyi unutmayın.');
      }
    } catch (err) {
      showToast('Görsel seçilemedi: ' + err.message, true);
    }
  }

  function toggleProviderSettingsVisibility() {
    const prov = byId('setAiProvider')?.value || 'gemini';
    const sec = byId('apiKeySection');
    if (sec) sec.style.display = prov === 'local' ? 'none' : 'block';
    const pRow = byId('geminiModelPresetRow');
    const fRow = byId('fallbackGeminiRow');
    if (pRow) pRow.style.display = prov === 'gemini' ? 'block' : 'none';
    if (fRow) fRow.style.display = prov === 'gemini' ? 'block' : 'none';
  }

  function collectSignatureProfileFromForm() {
    return {
      useParametricCorporateHtml: !state.sigUseImage,
      useImageSignature: state.sigUseImage,
      imageFileName: state.sigImageFileName || '',
      fullName: byId('sigProfFullName')?.value.trim() || '',
      title: byId('sigProfTitle')?.value.trim() || 'Öğrenci İşleri Büro Görevlisi',
      department: byId('sigProfDept')?.value.trim() || 'Öğrenci İşleri Direktörlüğü',
      campus: byId('sigProfCampus')?.value.trim() || 'Haliç Yerleşkesi',
      phone: byId('sigProfPhone')?.value.trim() || '0212 521 81 00',
      extension: byId('sigProfExt')?.value.trim() || '',
      email: byId('sigProfEmail')?.value.trim() || ''
    };
  }

  async function refreshCorporateSignaturePreview() {
    const box = byId('sigCorporatePreviewBox');
    if (!box) return;
    if (state.sigUseImage) {
      if (state.sigImageFileName) {
        const src = `https://imzalar.fsmvu.local/${encodeURIComponent(state.sigImageFileName)}`;
        box.innerHTML = `<img src="${src}" alt="Kurumsal İmza Görseli" style="max-width:100%;max-height:170px;border-radius:6px;display:block;" />`;
      } else {
        box.innerHTML = '<div class="field-hint">Yukarıdan .png veya .jpg imza görselinizi seçtiğinizde önizleme burada görünür.</div>';
      }
      return;
    }

    try {
      const r = await invokeHost('previewCorporateSignature', collectSignatureProfileFromForm());
      // Replace cid:fsmvu_logo with local logo asset for clean live preview
      box.innerHTML = (r.html || '').replace(/cid:fsmvu_logo/g, 'assets/fsmvu-logo.png');
    } catch {}
  }

  async function handleSaveCorporateSignature() {
    try {
      const r = await invokeHost('saveSignatures', { staffSignature: collectSignatureProfileFromForm() });
      state.sigDirty = false;
      if (r.bootstrap) applyBootstrap(r.bootstrap, true);
      showToast('✓ Kurumsal e-posta imzanız kaydedildi.');
    } catch (err) {
      showToast('İmza kaydedilemedi: ' + err.message, true);
    }
  }

  async function handleSaveSettings() {
    try {
      const payload = {
        aiProvider: byId('setAiProvider').value,
        geminiModel: byId('setGeminiPreset').value,
        fallbackGeminiModel: byId('setFallbackGeminiPreset').value,
        newApiKey: byId('setApiKeyInput').value.trim(),
        autoSyncAnnouncements: byId('setAutoSyncAnn').checked,
        autoCheckUpdates: byId('setAutoCheckUpdates').checked,
        minimizeToTrayOnClose: byId('setMinimizeToTray').checked,
        darkMode: state.darkMode,
        staffSignature: collectSignatureProfileFromForm()
      };
      const r = await invokeHost('saveSettings', payload);
      byId('setApiKeyInput').value = '';
      state.settingsDirty = false;
      state.sigDirty = false;
      if (r.bootstrap) applyBootstrap(r.bootstrap, true);
      showToast('✓ Ayarlarınız güvenle kaydedildi.');
    } catch (err) {
      showToast('Ayarlar kaydedilemedi: ' + err.message, true);
    }
  }

  async function handleTestAiConnection() {
    const box = byId('aiTestResult');
    box.style.display = 'block';
    box.textContent = 'Bağlantı test ediliyor...';
    try {
      const prov = byId('setAiProvider').value;
      const s = state.bootstrap?.settings || {};
      const model = prov === 'gemini'
        ? byId('setGeminiPreset').value
        : prov === 'groq'
          ? (s.groqModel || 'llama-3.3-70b-versatile')
          : prov === 'openrouter'
            ? (s.openRouterModel || 'google/gemma-3-27b-it:free')
            : '';

      const r = await invokeHost('testAiConnection', {
        aiProvider: prov,
        newApiKey: byId('setApiKeyInput').value.trim(),
        model
      });
      box.textContent = (r.ok ? '✓ ' : '⚠️ ') + r.message;
    } catch (err) {
      box.textContent = '⚠️ ' + err.message;
    }
  }

  async function handleCheckUpdatesManual() {
    setText('updateCheckStatusText', 'Yeni sürüm kontrol ediliyor...');
    try {
      const res = await invokeHost('checkForUpdates');
      setText('updateCheckStatusText', res.message || '');
      if (res.hasUpdate && res.signatureVerified) showUpdateBanner(res);
      else showToast(res.message || 'Güncelleme kontrolü tamamlandı.', !res.checkedOk);
    } catch (err) {
      setText('updateCheckStatusText', 'Kontrol tamamlanamadı.');
      showToast(err.message, true);
    }
  }

  function showUpdateBanner(upd) {
    state.pendingUpdate = upd;
    setText('updateBannerTitle', `Yeni Sürüm Hazır: v${upd.latestVersion} (${upd.releaseDate || ''})`);
    setText('updateBannerNotes', (upd.releaseNotes || '').slice(0, 120));
    byId('updateBanner').style.display = 'flex';
  }

  async function handleInstallSignedUpdate() {
    if (!state.pendingUpdate) return;
    const btn = byId('updateInstallNowBtn');
    byId('updateProgressWrap').style.display = 'flex';
    if (btn) btn.disabled = true;
    try {
      // C# backend uses its own verified cached update metadata (ignores JS payload)
      const r = await invokeHost('installUpdate', {});
      if (!r.ok) {
        showToast(r.message || 'Güncelleme başlatılamadı.', true);
      }
    } catch (err) {
      showToast('Güncelleme hatası: ' + err.message, true);
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  function updateProgressUi(pct, dl, tot, status) {
    setText('updateProgressText', `${status} (${pct}%)`);
    byId('updateProgressFill').style.width = `${pct}%`;
  }

  function updateEngineStatusUi(s) {
    const prov = (s.aiProvider || 'local').toLowerCase();
    const activeCloud = prov !== 'local' && s.hasApiKey;
    setText('engineStatusTitle', activeCloud ? (prov === 'gemini' ? `Gemini · ${s.geminiModel}` : prov.toUpperCase()) : 'Mevzuat Motoru');
    setText('engineStatusSub', activeCloud ? (s.hasPersonalApiKey ? 'Kişisel Anahtar Aktif' : 'Kurumsal Anahtar Aktif') : 'Çevrimdışı Hazır');
  }

  function renderQuotaStrip(s, q) {
    const prov = (s.aiProvider || 'local').toLowerCase();
    const activeCloud = prov !== 'local' && s.hasApiKey;
    const track = byId('quotaBarTrack');
    const fill = byId('quotaBarFill');
    const link = byId('quotaRealLinkBtn');
    if (!activeCloud || !q) {
      setText('quotaText', 'Çevrimdışı Mevzuat Arama ve Anlık Hazır Cevaplar Aktif');
      if (track) track.style.display = 'none';
      if (link) link.style.display = 'none';
      return;
    }
    const lastTok = (q.lastPromptTokens || 0) + (q.lastOutputTokens || 0);
    setText('quotaText', `Bugün: ${q.usedToday}/${q.dailyLimit} mesaj · 1dk: ${q.usedLastMinute}/${q.rpmLimit} · Son yanıt: ${lastTok.toLocaleString('tr-TR')} birim · Yenilenme: ${q.resetCountdownText}`);
    if (track && fill) {
      track.style.display = 'inline-block';
      fill.style.width = `${Math.min(100, Math.round((q.usedToday / Math.max(1, q.dailyLimit)) * 100))}%`;
    }
    if (link) link.style.display = prov === 'gemini' ? 'inline-flex' : 'none';
  }

  // =========================================================================
  // KVKK-Safe Local Chat History Sessions (Zero Raw PII + Compact Citations)
  // =========================================================================
  function loadLocalSessions() {
    state.sessions = safeJsonParse(localStorage.getItem(STORAGE_SESSIONS_KEY)) || [];
  }

  function saveActiveSessionKvkkSafe(safeQuery, resp) {
    if (!state.activeSessionId) {
      state.activeSessionId = 's_' + Date.now();
      state.sessions.unshift({ id: state.activeSessionId, title: safeQuery.slice(0, 48), turns: [] });
      state.sessions = state.sessions.slice(0, 12);
    }
    const compactResp = {
      answerMarkdown: resp.maskedItemCount > 0 ? '[KVKK korumalı yanıt — kişisel veriler geçmişe kaydedilmedi]\n\n' + stripPotentialPiiForStorage(resp.answerMarkdown || '') : (resp.answerMarkdown || ''),
      modeLabel: resp.modeLabel || '',
      servedFromCache: !!resp.servedFromCache,
      cacheLabel: resp.cacheLabel || '',
      isSmallTalk: !!resp.isSmallTalk,
      followUps: (resp.followUps || []).slice(0, 3),
      citations: (resp.citations || []).slice(0, 5).map((c) => ({
        docId: c.docId,
        title: c.title,
        category: c.category,
        normLevel: c.normLevel,
        validityStatus: c.validityStatus,
        heading: c.heading,
        page: c.page,
        fileType: c.fileType,
        relativePath: c.relativePath,
        sourceUrl: c.sourceUrl,
        isUserAdded: c.isUserAdded,
        isAnnouncement: c.isAnnouncement,
        excerpt: (c.excerpt || '').slice(0, 400)
      }))
    };

    const sess = state.sessions.find((x) => x.id === state.activeSessionId);
    if (sess) {
      sess.turns.push({ q: safeQuery, resp: compactResp });
      if (sess.turns.length > 20) sess.turns = sess.turns.slice(-20);
    }

    try {
      localStorage.setItem(STORAGE_SESSIONS_KEY, JSON.stringify(state.sessions));
    } catch {
      // Trim oldest sessions if storage quota is reached
      state.sessions = state.sessions.slice(0, 5);
      try { localStorage.setItem(STORAGE_SESSIONS_KEY, JSON.stringify(state.sessions)); } catch {}
    }
    renderHistorySelect();
  }

  function stripPotentialPiiForStorage(text) {
    return String(text || '')
      .replace(/\b\d{11}\b/g, '[KIMLIK_NO]')
      .replace(/\bTR\d{24}\b/gi, '[IBAN]')
      .replace(/[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}/gi, '[EPOSTA]');
  }

  function renderHistorySelect() {
    const sel = byId('chatHistorySelect');
    if (!sel) return;
    sel.innerHTML = '<option value="">Sohbet Geçmişi</option>' +
      state.sessions.map((s) => `<option value="${escapeHtml(s.id)}" ${s.id === state.activeSessionId ? 'selected' : ''}>${escapeHtml(s.title)}</option>`).join('');
    byId('topClearSessionBtn').style.display = state.activeSessionId ? 'inline-flex' : 'none';
  }

  function loadChatSession(id) {
    const sess = state.sessions.find((x) => x.id === id);
    if (!sess) return;
    state.activeSessionId = id;
    state.chatHistory = [];
    const box = byId('chatMessages');
    box.querySelectorAll('.chat-bubble').forEach((n) => n.remove());
    const welcome = byId('chatWelcome');
    if (welcome) welcome.style.display = 'none';
    sess.turns.forEach((t) => {
      appendUserBubble(t.q, false);
      appendAssistantBubble(t.resp, t.q);
      state.chatHistory.push({ role: 'user', content: t.q }, { role: 'assistant', content: t.resp.answerMarkdown || '' });
    });
    renderHistorySelect();
  }

  function deleteCurrentSession() {
    if (!state.activeSessionId) return;
    state.sessions = state.sessions.filter((x) => x.id !== state.activeSessionId);
    try { localStorage.setItem(STORAGE_SESSIONS_KEY, JSON.stringify(state.sessions)); } catch {}
    startNewChat();
  }

  function startNewChat() {
    state.activeSessionId = null;
    state.chatHistory = [];
    const box = byId('chatMessages');
    box.querySelectorAll('.chat-bubble').forEach((n) => n.remove());
    const welcome = byId('chatWelcome');
    if (welcome) welcome.style.display = 'block';
    renderHistorySelect();
  }

  // =========================================================================
  // Utilities
  // =========================================================================
  function byId(id) { return document.getElementById(id); }
  function setText(id, val) { const el = byId(id); if (el) el.textContent = String(val ?? ''); }
  function safeJsonParse(s) { try { return JSON.parse(s); } catch { return null; } }
  function decodeURIComponentSafe(s) { try { return decodeURIComponent(s); } catch { return s; } }

  function escapeHtml(s) {
    return String(s ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function normalizeTr(s) {
    return String(s ?? '')
      .toLocaleLowerCase('tr-TR')
      .replace(/ı/g, 'i')
      .replace(/ğ/g, 'g')
      .replace(/ü/g, 'u')
      .replace(/ş/g, 's')
      .replace(/ö/g, 'o')
      .replace(/ç/g, 'c')
      .replace(/â/g, 'a')
      .replace(/î/g, 'i')
      .replace(/û/g, 'u');
  }

  function truncateAtWord(text, maxLen) {
    const clean = String(text ?? '').replace(/\s+/g, ' ').trim();
    if (clean.length <= maxLen) return clean;
    const cut = clean.slice(0, maxLen);
    const lastSpace = cut.lastIndexOf(' ');
    return (lastSpace > maxLen * 0.6 ? cut.slice(0, lastSpace) : cut).replace(/[.,;:\-–]+$/, '') + '…';
  }

  function autoResizeTextarea(el, maxPx) {
    if (!el) return;
    el.style.height = 'auto';
    el.style.height = Math.min(el.scrollHeight, maxPx) + 'px';
  }

  function stripMarkdownForEmail(md) {
    return String(md ?? '').replace(/[#*>`]/g, '').replace(/\n{3,}/g, '\n\n').trim();
  }

  function highlightQueryTerms(escapedText, query) {
    const terms = (query || '').split(/\s+/).filter((t) => t.length >= 3).slice(0, 6);
    let out = escapedText;
    terms.forEach((t) => {
      const rx = new RegExp(`(${t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')})`, 'gi');
      out = out.replace(rx, '<mark>$1</mark>');
    });
    return out;
  }

  function debounce(fn, ms) {
    let t;
    return (...args) => { clearTimeout(t); t = setTimeout(() => fn(...args), ms); };
  }

  let toastTimer;
  function showToast(msg, isError = false) {
    const box = byId('toastBox');
    if (!box) return;
    box.textContent = msg;
    box.classList.toggle('error', !!isError);
    box.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => box.classList.remove('show'), 4200);
  }

  document.addEventListener('DOMContentLoaded', init);
})();
