/* FSMVU Ogrenci Isleri Mevzuat & Prosedur Asistani v1.0.0 — Frontend Controller */
'use strict';

(function () {
  const TAB_TITLES = {
    asistan: 'Yapay Zekâ Asistanı',
    eposta: 'Kurumsal E-Posta Merkezi',
    hesaplayicilar: 'ÖİDB Resmî Hesaplayıcılar',
    duyurular: 'Güncel Duyurular',
    kutuphane: 'Mevzuat Kütüphanesi',
    takvim: '2026–2027 Akademik Takvim',
    kaynaklar: 'Ortak Drive ve Kaynak Yönetimi',
    kvkk: 'KVKK Metin Maskeleyici',
    ayarlar: 'Ayarlar ve Kurumsal İmza'
  };

  // 4 focused 2x2 starter cards per audience (reduced noise)
  const STARTER_PROMPTS = {
    personel: [
      'Azami süresini dolduran öğrenciye verilecek 1. ve 2. ek sınav şartları nelerdir?',
      'Kurum içi yatay geçişte öğrencinin mevcut giriş bursu devam eder mi?',
      'Çift Anadal (ÇAP) başvurusunda minimum GANO, başarı dilimi ve ücret şartları nelerdir?',
      'Reşit öğrencinin not veya kayıt bilgisi velisine verilebilir mi (KVKK)?'
    ],
    ogrenci: [
      'Tek ders sınavına kimler başvurabilir ve şartları nelerdir?',
      'Mazeret sınavı başvurusu nasıl yapılır ve hangi sınavlarda geçerlidir?',
      'Kayıt dondurma süresi en fazla ne kadardır ve bursumu etkiler mi?',
      'Diploma nasıl teslim alınır? Vekâletle teslim alınabilir mi?'
    ]
  };

  // Library 5 main grouped pills (remaining sub-categories go to 'Diğer Kategoriler' dropdown)
  const LIB_MAIN_GROUPS = [
    { id: 'Tümü', label: 'Tümü', match: () => true },
    { id: 'Yönetmelikler', label: 'Yönetmelikler', match: (c) => /yönetmelik/i.test(c) && !/yök|kanun/i.test(c) },
    { id: 'Yönergeler', label: 'Yönergeler', match: (c) => /yönerge|usul|esas/i.test(c) },
    { id: 'YÖK ve Kanunlar', label: 'YÖK ve Kanunlar', match: (c) => /yök|kanun|resmî gazete|üst mevzuat/i.test(c) },
    { id: 'Kılavuz ve Formlar', label: 'Kılavuz ve Formlar', match: (c) => /kılavuz|form|dilekçe/i.test(c) }
  ];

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
  const STORAGE_PERF_KEY = 'fsmvu_perf_mode';
  const STORAGE_RAIL_KEY = 'fsmvu_sidebar_collapsed';

  const PRIVACY_PLACEHOLDER_RX = /^(?:AD_SOYAD|TC_KIMLIK|KIMLIK_NO|YABANCI_KIMLIK|OGRENCI_NO|TELEFON|EPOSTA|IBAN|SAGLIK_VERISI|BELGE_NO|BARKOD|ADRES|KART_NO|PASAPORT|DOGUM_TARIHI|SIFRE|OZEL_VERI|TARIH)(?:_\d+)?$/i;
  const CITATION_HINT_RX = /(?:yönetmelik|yönerge|kanun|madde|m\.\s*\d|s\.\s*\d|esas|takvim|duyuru|burs|kılavuz|yök|kvkk|fsmvü|2547|6698|7179|geçici)/i;

  const state = {
    bootstrap: null,
    activeTab: 'asistan',
    activeCalcTab: 'azami',
    starterAudience: 'personel',
    sessions: [],
    activeSessionId: null,
    chatHistory: [],
    pendingImageBase64: null,
    pendingImageMime: 'image/png',
    lastQueryForHighlight: '',
    drawerCurrentDocId: '',
    drawerCurrentUrl: '',
    drawerCurrentAnnItem: null,
    lastTransformFormat: '',
    // Mail state
    mailFolder: 'inbox',
    mailCategory: 'Tümü',
    mailMessages: [],
    selectedMailUid: '',
    selectedMailObj: null,
    activeLockedThreadHash: '',
    draftModalContext: null,
    // Filters
    annBoard: 'Tümü',
    libMainGroup: 'Tümü',
    libExactCategory: '',
    calPeriod: 'Tümü',
    lastFilteredCalEvents: [],
    pendingUpdate: null,
    kvkkLastVault: {},
    privacyBlur: false,
    darkMode: false,
    perfMode: 'standard',
    sidebarCollapsed: false,
    rightRailHidden: false,
    // Signature studio state
    sigUseImage: false,
    sigImageFileName: '',
    // Dirty-form guards to protect unsaved edits from background sync broadcasts
    settingsDirty: false,
    sigDirty: false
  };

  function svgIco(name, cls = 'ico-sm') {
    return `<svg class="ico ${cls}" aria-hidden="true"><use href="#ic-${name}"></use></svg>`;
  }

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
      } else if (msg.type === 'windowStateChanged') {
        const useEl = byId('winMaxIcon')?.querySelector('use');
        if (useEl) useEl.setAttribute('href', msg.maximized ? '#ic-restore' : '#ic-square');
      } else if (msg.type === 'announcementsUpdated' || msg.type === 'sharedDriveSynced') {
        if (msg.bootstrap) applyBootstrap(msg.bootstrap, false);
        if (msg.message) showToast(msg.message);
      } else if (msg.type === 'mailLiveDelta') {
        showToast(msg.message || 'Yeni @fsm.edu.tr e-postası geldi.');
        if (state.activeTab === 'eposta') {
          loadMailFolder(state.mailFolder, false);
        } else {
          refreshUnreadBadgeSilently(msg.addedCount || msg.newCount || 1);
        }
      } else if (msg.type === 'updateAvailable' && msg.update) {
        showUpdateBanner(msg.update);
      } else if (msg.type === 'updateProgress') {
        updateProgressUi(msg.percent, msg.downloadedMb, msg.totalMb, msg.status);
      }
    });
  }

  // =========================================================================
  // Initialization & Balanced Glass Performance Engine (No False Auto-Lite)
  // =========================================================================
  async function init() {
    bindHostEvents();
    loadLocalSessions();
    initLocalUiPrefs();
    bindAllEvents();
    renderStarterPrompts();
    renderKvkkVaultFields();
    updateYatayFieldVisibility();
    renderStudentContextChips();

    // Auto-hide right rail only on narrow screens (<1320px)
    applyRightRailUi(window.innerWidth < 1320);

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

  function initLocalUiPrefs() {
    try {
      const savedDark = localStorage.getItem(STORAGE_DARK_KEY) === '1';
      applyDarkModeUi(savedDark);

      const savedRail = localStorage.getItem(STORAGE_RAIL_KEY) === '1';
      applySidebarCollapsedUi(savedRail);

      const savedPerf = localStorage.getItem(STORAGE_PERF_KEY) || 'standard';
      applyPerfModeUi(savedPerf);
    } catch {}
  }

  function resolveEffectivePerf(mode) {
    if (mode === 'lite') return 'lite';
    if (mode === 'standard' || mode === 'full') return 'standard';
    try {
      const reduced = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
      const veryLowCores = typeof navigator.hardwareConcurrency === 'number' && navigator.hardwareConcurrency > 0 && navigator.hardwareConcurrency <= 2;
      if (reduced || veryLowCores) return 'lite';
    } catch {}
    return 'standard';
  }

  function applyPerfModeUi(mode) {
    const normalized = mode === 'full' ? 'standard' : (['standard', 'auto', 'lite'].includes(mode) ? mode : 'standard');
    state.perfMode = normalized;
    const effective = resolveEffectivePerf(normalized);
    document.documentElement.setAttribute('data-perf', effective);
    try { localStorage.setItem(STORAGE_PERF_KEY, normalized); } catch {}

    const btn = byId('topPerfModeBtn');
    const lbl = byId('topPerfModeLbl');
    if (btn) {
      btn.classList.toggle('active', effective === 'lite');
      btn.title = effective === 'lite'
        ? 'Hafif Performans Modu Aktif (Dengeli Cam için tıklayın)'
        : 'Dengeli Cam Modu Aktif (Hafif Performans Modu için tıklayın)';
    }
    if (lbl) lbl.textContent = effective === 'lite' ? 'Hafif' : 'Cam';

    const sel = byId('setPerfMode');
    if (sel && !state.settingsDirty) sel.value = normalized;
  }

  function applySidebarCollapsedUi(collapsed) {
    state.sidebarCollapsed = !!collapsed;
    document.documentElement.classList.remove('rail-collapsed-init');
    document.body.classList.toggle('rail-collapsed', state.sidebarCollapsed);
    try { localStorage.setItem(STORAGE_RAIL_KEY, state.sidebarCollapsed ? '1' : '0'); } catch {}
    const btn = byId('sidebarCollapseBtn');
    if (btn) btn.classList.toggle('active', state.sidebarCollapsed);
  }

  function applyRightRailUi(hidden) {
    state.rightRailHidden = !!hidden;
    const rail = byId('chatRail');
    if (rail) rail.classList.toggle('hidden-rail', state.rightRailHidden);
    const btn = byId('chatRailToggleBtn');
    if (btn) {
      btn.classList.toggle('active', !state.rightRailHidden);
      btn.title = state.rightRailHidden ? 'Takvim ve duyuru panelini göster' : 'Takvim ve duyuru panelini gizle';
    }
  }

  function applyDarkModeUi(isDark) {
    state.darkMode = !!isDark;
    document.documentElement.classList.remove('dark-mode-init');
    document.body.classList.toggle('dark-mode', state.darkMode);
    try { localStorage.setItem(STORAGE_DARK_KEY, state.darkMode ? '1' : '0'); } catch {}

    const dmBtn = byId('topDarkModeBtn');
    const dmLbl = byId('topDarkModeLbl');
    const iconUse = byId('topDarkModeIcon')?.querySelector('use');
    if (iconUse) iconUse.setAttribute('href', state.darkMode ? '#ic-sun' : '#ic-moon');
    if (dmLbl) dmLbl.textContent = state.darkMode ? 'Açık' : 'Koyu';
    if (dmBtn) {
      dmBtn.classList.toggle('active', state.darkMode);
      dmBtn.title = state.darkMode ? 'Açık Temaya Geç' : 'Koyu Temaya Geç';
    }

    if (state.selectedMailObj && state.selectedMailObj.htmlBody) {
      const mFrame = byId('mailHtmlPreviewFrame');
      if (mFrame) mFrame.srcdoc = wrapMailHtmlWithCsp(state.selectedMailObj.htmlBody);
    }
    if (state.drawerCurrentAnnItem && byId('docDrawerBackdrop')?.classList.contains('open')) {
      const aFrame = byId('drawerAnnFrame');
      if (aFrame && aFrame.style.display !== 'none') {
        aFrame.srcdoc = wrapAnnouncementHtmlSandboxed(state.drawerCurrentAnnItem);
      }
    }
  }

  function applyBootstrap(data, forceFormSync = false) {
    state.bootstrap = data;
    const s = data.settings || {};

    applyDarkModeUi(!!s.darkMode);
    if (typeof s.perfMode === 'string' && s.perfMode) applyPerfModeUi(s.perfMode);
    if (typeof s.sidebarCollapsed === 'boolean') applySidebarCollapsedUi(s.sidebarCollapsed);

    const hideSysEl = byId('mailHideSystemToggle');
    if (hideSysEl && typeof s.hideSystemMailAlerts === 'boolean') {
      hideSysEl.checked = s.hideSystemMailAlerts;
    }

    setText('navDocCount', data.stats?.totalDocs ?? 67);
    setText('navAnnCount', data.stats?.announcementCount ?? 0);
    setText('sidebarVersion', `v${data.appVersion || '1.0.0'} · Öğrenci İşleri Büro Görevlisi`);
    setText(
      'aboutBuildInfo',
      `Sürüm: ${data.appVersion || '1.0.0'} · Derleme: ${data.buildTimestampFormatted || ''} · @fsm.edu.tr Ortak Drive ve Gmail Taslak Entegrasyonu`
    );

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

  function closeAllFloatingPopovers() {
    const ctx = byId('studentCtxBar');
    if (ctx) ctx.style.display = 'none';
    const qPop = byId('quotaPopover');
    if (qPop) qPop.style.display = 'none';
    const mMenu = byId('mailMoreMenu');
    if (mMenu) mMenu.style.display = 'none';
    byId('mailMoreMenuBtn')?.setAttribute('aria-expanded', 'false');
  }

  function bindAllEvents() {
    // Global click-outside dismissal for popovers & dropdowns
    document.addEventListener('click', (e) => {
      if (!e.target.closest('#studentCtxBar, #ctxToggleBtn')) {
        const ctx = byId('studentCtxBar');
        if (ctx) ctx.style.display = 'none';
      }
      if (!e.target.closest('#quotaPopover, #quotaCompactBtn')) {
        const qPop = byId('quotaPopover');
        if (qPop) qPop.style.display = 'none';
      }
      if (!e.target.closest('#mailMoreMenu, #mailMoreMenuBtn')) {
        const mMenu = byId('mailMoreMenu');
        if (mMenu) mMenu.style.display = 'none';
        byId('mailMoreMenuBtn')?.setAttribute('aria-expanded', 'false');
      }
    });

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
        if (state.privacyBlur) togglePrivacyBlur();
        else {
          closeAllFloatingPopovers();
          closeDrawer();
          closeEmailModal();
          closeTransformModal();
        }
      }
    });

    // Global image paste when Assistant tab is active
    document.addEventListener('paste', (e) => {
      if (state.activeTab !== 'asistan') return;
      const tag = (e.target && e.target.tagName) ? e.target.tagName.toLowerCase() : '';
      if (e.target && e.target.id === 'chatInput') return;
      if (tag === 'input' || tag === 'textarea') return;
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

    // Custom Win10/11 Borderless Chrome Drag + Window Controls
    document.querySelectorAll('[data-drag-region="true"]').forEach((region) => {
      region.addEventListener('mousedown', (e) => {
        if (e.button !== 0) return;
        if (e.target.closest('button, input, select, textarea, a, label, [role="button"]')) return;
        invokeHost('windowStartDrag').catch(() => {});
      });
      region.addEventListener('dblclick', (e) => {
        if (e.target.closest('button, input, select, textarea, a, label, [role="button"]')) return;
        invokeHost('windowToggleMaximize').catch(() => {});
      });
    });
    byId('winMinBtn')?.addEventListener('click', () => invokeHost('windowMinimize').catch(() => {}));
    byId('winMaxBtn')?.addEventListener('click', () => invokeHost('windowToggleMaximize').catch(() => {}));
    byId('winCloseBtn')?.addEventListener('click', () => invokeHost('windowClose').catch(() => {}));

    // Sidebar collapse & navigation
    byId('sidebarCollapseBtn')?.addEventListener('click', async () => {
      applySidebarCollapsedUi(!state.sidebarCollapsed);
      try { await invokeHost('saveSettings', { sidebarCollapsed: state.sidebarCollapsed }); } catch {}
    });
    byId('chatRailToggleBtn')?.addEventListener('click', () => applyRightRailUi(!state.rightRailHidden));
    byId('chatRailCloseBtn')?.addEventListener('click', () => applyRightRailUi(true));

    document.querySelectorAll('.side-nav-btn[data-tab]').forEach((btn) => {
      btn.addEventListener('click', () => switchTab(btn.dataset.tab));
    });
    document.querySelectorAll('[data-goto]').forEach((btn) => {
      btn.addEventListener('click', () => switchTab(btn.dataset.goto));
    });

    byId('sideOpenFsmMailBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: 'https://mail.google.com/' }).catch(() => {}));
    byId('sideOpenNotebookBtn')?.addEventListener('click', () => {
      const nbUrl = state.bootstrap?.settings?.notebookUrl || 'https://notebooklm.google.com/';
      invokeHost('openUrl', { url: nbUrl }).catch(() => {});
    });
    byId('sidebarEngineCard')?.addEventListener('click', () => switchTab('ayarlar'));
    byId('onboardingSignInBtn')?.addEventListener('click', handleOAuthSignIn);

    // Topbar controls
    byId('topDarkModeBtn')?.addEventListener('click', toggleDarkMode);
    byId('topPerfModeBtn')?.addEventListener('click', togglePerfModeQuick);
    byId('topPrivacyToggleBtn')?.addEventListener('click', togglePrivacyBlur);
    byId('privacyShieldDismissBtn')?.addEventListener('click', togglePrivacyBlur);
    byId('privacyShieldOverlay')?.addEventListener('click', (e) => {
      if (e.target === byId('privacyShieldOverlay')) togglePrivacyBlur();
    });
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

    // Progressive Disclosure: Student Context Popover & Active Chips
    byId('ctxToggleBtn')?.addEventListener('click', () => {
      const pop = byId('studentCtxBar');
      if (!pop) return;
      const open = pop.style.display === 'none';
      closeAllFloatingPopovers();
      pop.style.display = open ? 'block' : 'none';
    });
    byId('ctxCloseBtn')?.addEventListener('click', () => {
      if (byId('studentCtxBar')) byId('studentCtxBar').style.display = 'none';
    });
    ['ctxLevel', 'ctxEntryYear', 'ctxChannel', 'ctxScholarship'].forEach((id) => {
      byId(id)?.addEventListener('change', renderStudentContextChips);
    });
    byId('ctxResetBtn')?.addEventListener('click', () => {
      ['ctxLevel', 'ctxEntryYear', 'ctxChannel', 'ctxScholarship'].forEach((id) => {
        const el = byId(id);
        if (el) el.value = '';
      });
      renderStudentContextChips();
      showToast('Öğrenci bağlam filtreleri sıfırlandı.');
    });

    // Progressive Disclosure: Compact Quota Popover
    byId('quotaCompactBtn')?.addEventListener('click', () => {
      const pop = byId('quotaPopover');
      if (!pop) return;
      const open = pop.style.display === 'none';
      closeAllFloatingPopovers();
      pop.style.display = open ? 'block' : 'none';
    });
    byId('quotaPopoverCloseBtn')?.addEventListener('click', () => {
      if (byId('quotaPopover')) byId('quotaPopover').style.display = 'none';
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
        showToast(`${res.maskedItemCount || 0} kişisel veri yerelde gizlendi.`);
      } catch (err) {
        showToast(err.message, true);
      }
    });
    byId('quotaConnectApiBtn')?.addEventListener('click', () => {
      closeAllFloatingPopovers();
      switchTab('ayarlar');
    });
    byId('quotaRealLinkBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: 'https://aistudio.google.com/rate-limit' }).catch(() => {}));

    // Mail Center (Single Bar + 'Diğer' Dropdown)
    byId('mailMoreMenuBtn')?.addEventListener('click', () => {
      const menu = byId('mailMoreMenu');
      if (!menu) return;
      const open = menu.style.display === 'none';
      closeAllFloatingPopovers();
      menu.style.display = open ? 'flex' : 'none';
      byId('mailMoreMenuBtn')?.setAttribute('aria-expanded', open ? 'true' : 'false');
    });
    byId('mailOAuthSignInBtn')?.addEventListener('click', handleOAuthSignIn);
    byId('mailOAuthSignOutBtn')?.addEventListener('click', () => { closeAllFloatingPopovers(); handleOAuthSignOut(); });
    byId('mailRefreshBtn')?.addEventListener('click', () => loadMailFolder(state.mailFolder, true));
    byId('mailSyncDriveBtn')?.addEventListener('click', () => { closeAllFloatingPopovers(); handleSyncSharedDrive(); });
    byId('mailOpenWebBtn')?.addEventListener('click', () => { closeAllFloatingPopovers(); invokeHost('openUrl', { url: 'https://mail.google.com/' }).catch(() => {}); });
    byId('mailQuickManualBtn')?.addEventListener('click', () => {
      closeAllFloatingPopovers();
      openEmailDraftModal({
        to: '', subject: '', body: '', incomingMessage: '', senderName: '', senderEmail: '', threadId: '', inReplyTo: '', groupWarning: ''
      });
    });
    byId('mailHideSystemToggle')?.addEventListener('change', (e) => {
      const checked = !!e.target.checked;
      renderMailCategoryBar();
      renderMailList();
      invokeHost('saveSettings', { hideSystemMailAlerts: checked }).catch(() => {});
    });
    byId('mailSearchInput')?.addEventListener('input', debounce(renderMailList, 120));
    document.querySelectorAll('#mailFolderTabs .folder-tab').forEach((btn) => {
      btn.addEventListener('click', () => {
        releaseActiveMailLock();
        document.querySelectorAll('#mailFolderTabs .folder-tab').forEach((b) => b.classList.remove('active'));
        btn.classList.add('active');
        state.mailFolder = btn.dataset.folder || 'inbox';
        loadMailFolder(state.mailFolder, false);
      });
    });

    // Calculators Studio Selector (1 active tool at a time)
    document.querySelectorAll('#calcSelectorBar .calc-sel-card').forEach((btn) => {
      btn.addEventListener('click', () => switchCalcTab(btn.dataset.calcTab || 'azami'));
    });
    byId('calcAzamiBtn')?.addEventListener('click', runCalcAzami);
    byId('calcBursBtn')?.addEventListener('click', runCalcBurs);
    byId('calcYatayBtn')?.addEventListener('click', runCalcYatay);
    byId('calcYokBtn')?.addEventListener('click', runCalcYok);
    byId('cYgType')?.addEventListener('change', updateYatayFieldVisibility);

    document.querySelectorAll('.calc-card').forEach((card) => {
      card.addEventListener('keydown', (e) => {
        if (e.key !== 'Enter' || e.target.tagName !== 'INPUT') return;
        e.preventDefault();
        const kind = card.dataset.calcForm;
        if (kind === 'azami') runCalcAzami();
        else if (kind === 'burs') runCalcBurs();
        else if (kind === 'yatay') runCalcYatay();
        else if (kind === 'yok') runCalcYok();
      });
    });

    // Announcements
    byId('annSyncNowBtn')?.addEventListener('click', handleManualSyncAnnouncements);
    byId('annOpenWebBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: 'https://ogrenci.fsm.edu.tr/' }).catch(() => {}));
    byId('annSearchInput')?.addEventListener('input', debounce(renderAnnouncementsView, 120));

    // Library (5 main pills + 'Diğer Kategoriler' dropdown)
    byId('libSearchInput')?.addEventListener('input', debounce(handleLibrarySearch, 120));
    byId('libOpenFolderBtn')?.addEventListener('click', () => invokeHost('openDataFolder', { which: 'sources' }).catch(() => {}));
    byId('libOtherCatSelect')?.addEventListener('change', (e) => {
      const val = e.target.value || '';
      if (val) {
        state.libExactCategory = val;
        state.libMainGroup = '';
      } else {
        state.libExactCategory = '';
        state.libMainGroup = 'Tümü';
      }
      renderLibraryView();
    });

    // Calendar (Single filter strip with period select)
    byId('calSearchInput')?.addEventListener('input', debounce(renderCalendarView, 120));
    byId('calPeriodSelect')?.addEventListener('change', (e) => {
      state.calPeriod = e.target.value || 'Tümü';
      renderCalendarView();
    });
    byId('calShowPastToggle')?.addEventListener('change', renderCalendarView);
    byId('calLevelSelect')?.addEventListener('change', renderCalendarView);
    byId('calAudienceSelect')?.addEventListener('change', renderCalendarView);
    byId('calExportAllIcsBtn')?.addEventListener('click', exportFullCalendarIcs);
    byId('calOpenOfficialBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: state.bootstrap?.calendar?.source_url || 'https://ogrenci.fsm.edu.tr/' }).catch(() => {}));

    // Shared Drive & Admin Sources
    byId('srcSyncDriveNowBtn')?.addEventListener('click', handleSyncSharedDrive);
    byId('srcOpenUserDirBtn')?.addEventListener('click', () => invokeHost('openDataFolder', { which: 'user' }).catch(() => {}));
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
      try {
        await invokeHost('copyText', { text: txt, enforceGuard: false });
        showToast('Güvenli gizlenmiş metin kopyalandı.');
      } catch (err) {
        showToast('Kopyalama hatası: ' + err.message, true);
      }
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
      try {
        await invokeHost('kvkkClearVault');
        state.kvkkLastVault = {};
        renderKvkkVaultFields();
        showToast('Geçici bellek temizlendi.');
      } catch (err) {
        showToast(err.message, true);
      }
    });
    byId('kvkkRestoreBtn')?.addEventListener('click', runExternalKvkkRestore);
    byId('kvkkCopyRestoredBtn')?.addEventListener('click', async () => {
      const txt = byId('kvkkRestoredOutput')?.value || '';
      if (!txt) return;
      try {
        const res = await invokeHost('copyText', { text: txt, enforceGuard: true });
        if (res.blocked) showToast(res.message, true);
        else showToast('Gerçek verilerle doldurulmuş metin kopyalandı.');
      } catch (err) {
        showToast('Kopyalama hatası: ' + err.message, true);
      }
    });

    // Settings & Visual Corporate Signature Studio
    const markSettingsDirty = () => { state.settingsDirty = true; };
    ['setPerfMode', 'setAiProvider', 'setGeminiPreset', 'setFallbackGeminiPreset', 'setApiKeyInput', 'setAutoSyncAnn', 'setAutoCheckUpdates', 'setMinimizeToTray'].forEach((id) => {
      byId(id)?.addEventListener('change', markSettingsDirty);
      byId(id)?.addEventListener('input', markSettingsDirty);
    });

    byId('setPerfMode')?.addEventListener('change', (e) => applyPerfModeUi(e.target.value));
    byId('setAiProvider')?.addEventListener('change', toggleProviderSettingsVisibility);
    byId('openAiStudioBtn')?.addEventListener('click', () => invokeHost('openUrl', { url: 'https://aistudio.google.com/apikey' }).catch(() => {}));
    byId('clearApiKeyBtn')?.addEventListener('click', async () => {
      try {
        const r = await invokeHost('saveSettings', { clearApiKey: true });
        state.settingsDirty = false;
        if (r.bootstrap) applyBootstrap(r.bootstrap, true);
        showToast('Kişisel anahtar temizlendi (varsa Ortak Drive anahtarı aktif kalır).');
      } catch (err) {
        showToast(err.message, true);
      }
    });
    byId('testAiBtn')?.addEventListener('click', handleTestAiConnection);
    byId('saveSettingsBtn')?.addEventListener('click', handleSaveSettings);
    byId('checkUpdatesNowBtn')?.addEventListener('click', handleCheckUpdatesManual);

    // Visual Signature Studio tabs & inputs
    byId('sigModeTemplateBtn')?.addEventListener('click', () => { state.sigDirty = true; setSignatureMode(false); });
    byId('sigModeImageBtn')?.addEventListener('click', () => { state.sigDirty = true; setSignatureMode(true); });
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
      if (state.pendingUpdate?.releasePageUrl) invokeHost('openUrl', { url: state.pendingUpdate.releasePageUrl }).catch(() => {});
    });
    byId('updateDismissBtn')?.addEventListener('click', () => { byId('updateBanner').style.display = 'none'; });

    // Drawer & Modals
    byId('drawerCloseBtn')?.addEventListener('click', closeDrawer);
    byId('docDrawerBackdrop')?.addEventListener('click', (e) => { if (e.target === byId('docDrawerBackdrop')) closeDrawer(); });
    byId('drawerOpenExternalBtn')?.addEventListener('click', () => {
      if (state.drawerCurrentDocId) invokeHost('openDocumentExternal', { docId: state.drawerCurrentDocId }).catch((err) => showToast(err.message, true));
    });
    byId('drawerOpenUrlBtn')?.addEventListener('click', () => {
      if (state.drawerCurrentUrl) invokeHost('openUrl', { url: state.drawerCurrentUrl }).catch(() => {});
    });

    byId('emailModalCloseBtn')?.addEventListener('click', closeEmailModal);
    byId('emailModalBackdrop')?.addEventListener('click', (e) => { if (e.target === byId('emailModalBackdrop')) closeEmailModal(); });
    byId('emRegenerateBtn')?.addEventListener('click', regenerateEmailDraftInModal);
    byId('emApplyFillBtn')?.addEventListener('click', applyLocalFillToDraftModal);
    byId('emCopyAllBtn')?.addEventListener('click', copyDraftFromModalGuarded);
    byId('emSaveGmailDraftBtn')?.addEventListener('click', saveGmailDraftAndOpenWebmail);

    byId('transformModalCloseBtn')?.addEventListener('click', closeTransformModal);
    byId('transformModalBackdrop')?.addEventListener('click', (e) => { if (e.target === byId('transformModalBackdrop')) closeTransformModal(); });
    byId('transformModalCopyBtn')?.addEventListener('click', async () => {
      const txt = byId('transformModalText')?.value || '';
      try {
        const res = await invokeHost('copyText', { text: txt, enforceGuard: true });
        if (res.blocked) showToast(res.message, true);
        else showToast('Metin kopyalandı.');
      } catch (err) {
        showToast('Kopyalama hatası: ' + err.message, true);
      }
    });
    byId('transformModalToDraftBtn')?.addEventListener('click', () => {
      const txt = byId('transformModalText')?.value || '';
      const title = byId('transformModalTitle')?.textContent || 'FSMVÜ Bilgilendirme';
      const tone = state.lastTransformFormat === 'english_reply' ? 'english' : 'ogrenci';
      closeTransformModal();
      openEmailDraftModal({ to: '', subject: title, body: txt, tone });
    });
  }

  // =========================================================================
  // Theme, Perf Mode, Privacy Shield & Navigation
  // =========================================================================
  async function toggleDarkMode() {
    applyDarkModeUi(!state.darkMode);
    try { await invokeHost('saveSettings', { darkMode: state.darkMode }); } catch {}
  }

  async function togglePerfModeQuick() {
    const curEff = resolveEffectivePerf(state.perfMode);
    const nextMode = curEff === 'lite' ? 'standard' : 'lite';
    applyPerfModeUi(nextMode);
    showToast(nextMode === 'lite' ? 'Hafif Performans Modu açıldı.' : 'Dengeli Cam Modu açıldı.');
    try { await invokeHost('saveSettings', { perfMode: nextMode }); } catch {}
  }

  function togglePrivacyBlur() {
    state.privacyBlur = !state.privacyBlur;
    document.body.classList.toggle('privacy-blur', state.privacyBlur);
    const btn = byId('topPrivacyToggleBtn');
    const useEl = btn?.querySelector('use');
    if (btn) {
      btn.classList.toggle('active-danger', state.privacyBlur);
      btn.title = state.privacyBlur ? 'Gizlilik Kalkanını Kaldır (Ctrl+Shift+H)' : 'Banko Ekran Gizliliği (Ctrl+Shift+H)';
    }
    if (useEl) useEl.setAttribute('href', state.privacyBlur ? '#ic-eye-off' : '#ic-eye');
  }

  function switchTab(tab) {
    if (state.activeTab === 'eposta' && tab !== 'eposta') {
      releaseActiveMailLock();
    }
    closeAllFloatingPopovers();
    state.activeTab = tab;
    const activeSideTab = tab === 'kaynaklar' ? 'kutuphane' : tab;
    document.querySelectorAll('.side-nav-btn').forEach((b) => b.classList.toggle('active', b.dataset.tab === activeSideTab));
    document.querySelectorAll('.view-panel').forEach((p) => p.classList.toggle('active', p.id === `view-${tab}`));
    setText('topbarHeading', TAB_TITLES[tab] || 'FSMVÜ Mevzuat Asistanı');
    const chatCtrl = byId('topbarChatControls');
    if (chatCtrl) chatCtrl.style.display = tab === 'asistan' ? 'flex' : 'none';

    if (tab === 'eposta' && state.bootstrap?.settings?.oAuthConnected && state.mailMessages.length === 0) {
      loadMailFolder('inbox', false);
    }
  }

  function switchCalcTab(calcKey) {
    state.activeCalcTab = calcKey;
    document.querySelectorAll('#calcSelectorBar .calc-sel-card').forEach((b) => {
      const isAct = b.dataset.calcTab === calcKey;
      b.classList.toggle('active', isAct);
      b.setAttribute('aria-selected', isAct ? 'true' : 'false');
    });
    document.querySelectorAll('.calc-studio-panel').forEach((p) => {
      p.classList.toggle('active', p.id === `calcPanel-${calcKey}`);
    });
  }

  // =========================================================================
  // Chat, Local Offline OCR, Context Chips & Clickable Evidence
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

  function renderStudentContextChips() {
    const wrap = byId('ctxActiveChips');
    const btn = byId('ctxToggleBtn');
    const ctx = getSelectedStudentContext();
    const active = [ctx.level, ctx.entryYear, ctx.admissionChannel, ctx.scholarshipStatus].filter(Boolean);
    if (btn) btn.classList.toggle('active', active.length > 0);
    if (!wrap) return;
    wrap.innerHTML = active.map((v) => `<span class="ctx-chip-tag">${escapeHtml(v)}</span>`).join('');
  }

  function attachLocalOcrImage(file) {
    if (file.size > 15 * 1024 * 1024) {
      showToast('Görsel 15 MB sınırını aşıyor. Lütfen daha küçük bir ekran görüntüsü seçin.', true);
      return;
    }
    const reader = new FileReader();
    reader.onerror = () => showToast('Görsel okunamadı.', true);
    reader.onload = () => {
      state.pendingImageBase64 = reader.result;
      state.pendingImageMime = file.type || 'image/png';
      const bar = byId('attachedImgBar');
      const thumb = byId('attachedImgThumb');
      if (thumb) thumb.src = reader.result;
      if (bar) bar.style.display = 'flex';
      showToast('Belge görseli eklendi — Çevrimdışı okunup kişisel veriler gizlenecek.');
    };
    reader.readAsDataURL(file);
  }

  function clearAttachedImage() {
    state.pendingImageBase64 = null;
    const bar = byId('attachedImgBar');
    const thumb = byId('attachedImgThumb');
    if (thumb) thumb.removeAttribute('src');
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

    closeAllFloatingPopovers();
    const welcome = byId('chatWelcome');
    if (welcome) welcome.style.display = 'none';

    const ctx = getSelectedStudentContext();
    state.lastQueryForHighlight = q;
    appendUserBubble(q || '[Ekran görüntüsü — Çevrimdışı Belge Okuma ve KVKK Korumalı]', !!img);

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
        const safeUserText = (resp.maskedQueryPreview && resp.maskedQueryPreview.trim())
          ? resp.maskedQueryPreview
          : (q || '[Çevrimdışı Okunan Belge]');
        const safeAssistantText = resp.maskedAnswerMarkdown || stripPotentialPiiForStorage(resp.answerMarkdown || '');
        state.chatHistory.push({ role: 'user', content: safeUserText });
        state.chatHistory.push({ role: 'assistant', content: safeAssistantText });
        if (state.chatHistory.length > 16) state.chatHistory = state.chatHistory.slice(-12);
        saveActiveSessionKvkkSafe(safeUserText, resp);
      }

      if (resp.quota) renderQuotaStrip(state.bootstrap?.settings || {}, resp.quota);
    } catch (err) {
      loadingEl.remove();
      appendAssistantBubble({
        answerMarkdown: `Yanıt üretilirken bir sorun oluştu: ${err.message}`,
        modeLabel: 'Uyarı',
        isSmallTalk: true
      }, q);
    } finally {
      if (sendBtn) sendBtn.disabled = false;
    }
  }

  function appendUserBubble(text, hasOcrImg) {
    const box = byId('chatMessages');
    const div = document.createElement('div');
    div.className = 'chat-bubble user';
    div.innerHTML = `<div class="msg-body">${escapeHtml(text).replace(/\n/g, '<br/>')}${hasOcrImg ? `<div style="margin-top:5px;font-size:11px;opacity:0.86;display:inline-flex;align-items:center;gap:4px;">${svgIco('shield', 'ico-xs')} Çevrimdışı belge okuma ile metne çevrildi</div>` : ''}</div>`;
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
      ? `<span class="cache-pill-badge">${svgIco('bolt', 'ico-xs')} ${escapeHtml(resp.cacheLabel || 'Anlık Hazır Cevap')}</span>`
      : '';
    const fallbackBanner = resp.fallbackNotice
      ? `<div class="group-guard-banner" style="margin:6px 0;">${escapeHtml(resp.fallbackNotice)}</div>`
      : '';

    const maskedPreviewHtml = resp.maskedQueryPreview && resp.maskedItemCount > 0
      ? `<details class="masked-preview-details"><summary>${svgIco('shield', 'ico-xs')} Kişisel Veri Koruması Önizlemesi (${resp.maskedItemCount} bilgi gizlendi)</summary><div class="masked-preview-body">${escapeHtml(resp.maskedQueryPreview)}</div></details>`
      : '';

    const citePillsHtml = citations.length > 0
      ? `<div class="citations-row">${citations.map((c, idx) =>
          `<button type="button" class="cite-pill" data-cidx="${idx}" title="Resmî tam madde metnini aç">${svgIco('book', 'ico-xs')} ${escapeHtml(c.title)} ${c.fileType === 'PDF' ? `(s.${c.page})` : ''} · <small>${escapeHtml(c.normLevel || '')}</small></button>`
        ).join('')}</div>`
      : '';

    const actionsHtml = !resp.isSmallTalk
      ? `<div class="msg-actions-row">
          <button type="button" class="btn btn-outline btn-sm act-copy">${svgIco('copy', 'ico-xs')}<span>Kopyala</span></button>
          <button type="button" class="btn btn-teal-soft btn-sm act-draft">${svgIco('mail', 'ico-xs')}<span>Gmail Taslağı</span></button>
          <button type="button" class="btn btn-outline btn-sm act-ebys">${svgIco('file', 'ico-xs')}<span>EBYS Üst Yazı</span></button>
          <button type="button" class="btn btn-outline btn-sm act-en"><span class="lang-tag-pill">EN</span><span>İngilizce Yanıt</span></button>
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

    div.querySelectorAll('.cite-pill, .inline-cite-btn').forEach((btn) => {
      btn.addEventListener('click', () => {
        const idx = Number(btn.dataset.cidx || 0);
        const c = citations[idx] || citations[0];
        if (c) openEvidenceDrawer(c, originalQuery);
      });
    });

    div.querySelector('.act-copy')?.addEventListener('click', async () => {
      try {
        const res = await invokeHost('copyText', { text: resp.answerMarkdown || '', enforceGuard: true });
        if (res.blocked) showToast(res.message, true);
        else showToast('Yanıt panoya kopyalandı.');
      } catch (err) {
        showToast('Kopyalama hatası: ' + err.message, true);
      }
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
        return `<button type="button" class="inline-cite-btn" data-cidx="${bestIdx}" title="Tam madde metnini aç">${svgIco('file', 'ico-xs')} ${inner}</button>`;
      });
    }
    return `<p>${html}</p>`;
  }

  async function openEvidenceDrawer(citation, query) {
    state.drawerCurrentDocId = citation.docId || '';
    state.drawerCurrentUrl = citation.sourceUrl || '';
    state.drawerCurrentAnnItem = null;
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
    const pdfBtnHtml = citation.fileType === 'PDF' && citation.relativePath
      ? `<button type="button" class="btn btn-teal btn-sm" id="evOpenPdfPageBtn">${svgIco('file', 'ico-xs')}<span>Orijinal PDF'i Sayfa ${citation.page || 1}'de Aç</span></button>`
      : '';

    const renderEvidenceBody = (txt) => {
      const highlightedBody = highlightQueryTerms(escapeHtml(txt), query || state.lastQueryForHighlight);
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
    };

    renderEvidenceBody(bodyText);
    byId('drawerOpenUrlBtn').style.display = state.drawerCurrentUrl ? 'inline-flex' : 'none';
    byId('drawerOpenExternalBtn').style.display = state.drawerCurrentDocId && !citation.isAnnouncement ? 'inline-flex' : 'none';
    byId('docDrawerBackdrop').classList.add('open');

    if (!citation.fullText && citation.docId && !citation.isAnnouncement) {
      try {
        const r = await invokeHost('readDocument', { docId: citation.docId });
        if (r && r.content && state.drawerCurrentDocId === citation.docId) {
          renderEvidenceBody(r.content.slice(0, 6000));
        }
      } catch {}
    }
  }

  async function runOutputTransform(sourceMarkdown, format) {
    state.lastTransformFormat = format;
    showToast(format === 'english_reply' ? 'Resmî İngilizce yanıt hazırlanıyor...' : 'EBYS Üst Yazı formatı hazırlanıyor...');
    try {
      const res = await invokeHost('transformAnswer', { sourceMarkdown, format });
      if (!res || res.ok === false) {
        showToast(res?.error || res?.message || 'Dönüştürme tamamlanamadı.', true);
        return;
      }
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
      pill.textContent = connected ? `${settings.oAuthUserEmail} · Canlı` : 'Bağlı Değil';
      pill.classList.toggle('connected', connected);
    }
    byId('mailOAuthSignInBtn').style.display = connected ? 'none' : 'inline-flex';
    byId('mailRefreshBtn').style.display = connected ? 'inline-flex' : 'none';
    byId('mailSyncDriveBtn').style.display = connected ? 'flex' : 'none';
    byId('mailOAuthSignOutBtn').style.display = connected ? 'flex' : 'none';
  }

  async function handleOAuthSignIn() {
    showToast('Tarayıcıda @fsm.edu.tr Google oturum açma ekranı açılıyor...');
    try {
      const res = await invokeHost('oauthSignIn');
      if (res.bootstrap) applyBootstrap(res.bootstrap, false);
      if (res.ok) {
        showToast(res.message);
        await loadMailFolder('inbox', true);
      } else {
        showToast(res.message, true);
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
      state.selectedMailObj = null;
      if (res.bootstrap) applyBootstrap(res.bootstrap, false);

      const badge = byId('navMailBadge');
      if (badge) { badge.textContent = '0'; badge.style.display = 'none'; }
      const catBar = byId('mailCategoryBar');
      if (catBar) catBar.innerHTML = '';

      const listPane = byId('mailListPane');
      if (listPane) {
        listPane.innerHTML = `
          <div class="empty-state-box">
            <div class="empty-ico">${svgIco('lock', 'ico-xl')}</div>
            <h3>@fsm.edu.tr Kurumsal E-Posta Merkezi</h3>
            <p>Oturum kapatıldı. E-postalarınızı görmek için yeniden <strong>@fsm.edu.tr ile Giriş Yap</strong> düğmesine tıklayın.</p>
          </div>`;
      }
      const detailPane = byId('mailDetailPane');
      if (detailPane) {
        detailPane.innerHTML = `
          <div class="empty-state-box">
            <div class="empty-ico">${svgIco('pen', 'ico-xl')}</div>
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
    showToast('@fsm.edu.tr Ortak Drive eşitleniyor...');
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
      const res = await invokeHost('getInboxUnreadCount');
      if (res && res.ok && typeof res.unreadCount === 'number') {
        updateMailUnreadBadge(res.unreadCount);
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
    const q = normalizeTr((byId('mailSearchInput')?.value || '').trim());
    const list = getVisibleBaseMails().filter((m) => {
      if (state.mailCategory !== 'Tümü' && m.category !== state.mailCategory) return false;
      if (!q) return true;
      return normalizeTr(`${m.fromName} ${m.subject} ${m.preview}`).includes(q);
    });

    if (list.length === 0) {
      pane.innerHTML = `<div class="empty-state-box"><p>Bu filtreye uygun e-posta bulunamadı.</p></div>`;
      return;
    }

    const frag = document.createDocumentFragment();
    list.forEach((m) => {
      const el = document.createElement('div');
      el.className = `mail-item ${m.uid === state.selectedMailUid ? 'active' : ''} ${m.isUnread ? 'unread' : ''}`;
      el.dataset.uid = m.uid;

      const lockHtml = m.lockStatus === 'LOCKED'
        ? `<span class="mail-lock-badge">${svgIco('lock', 'ico-xs')} İnceleniyor (${escapeHtml(m.lockedByName || 'Personel')})</span>`
        : m.lockStatus === 'DRAFTED'
          ? `<span class="mail-lock-badge drafted">${svgIco('pen', 'ico-xs')} Taslak Hazır (${escapeHtml(m.lockedByName || 'Personel')})</span>`
          : '';
      const attBadge = (m.attachments || []).length > 0
        ? ` <span class="att-count-mini">${svgIco('paperclip', 'ico-xs')}${m.attachments.length}</span>`
        : '';

      el.innerHTML = `
        <div class="mail-item-top">
          <strong>${m.isUnread ? '• ' : ''}${escapeHtml(m.fromName)}</strong>
          <span>${escapeHtml(m.dateDisplay)}${attBadge}</span>
        </div>
        <div class="mail-item-subj">${escapeHtml(m.subject)}</div>
        <div class="mail-item-prev">${escapeHtml(m.preview)}</div>
        <div class="mail-item-tags"><span class="cat-badge">${escapeHtml(m.category)}</span>${lockHtml}</div>
      `;
      el.addEventListener('click', () => selectMailMessage(m));
      frag.appendChild(el);
    });

    pane.innerHTML = '';
    pane.appendChild(frag);
  }

  function sanitizeMailHtmlImages(rawHtml) {
    let html = String(rawHtml || '');
    html = html.replace(/<img\b[^>]*\bsrc\s*=\s*["']\s*cid:[^"']*["'][^>]*>/gi,
      '<span class="cid-fallback">Ek görsel yukarıdaki Ekli Dosyalar bölümünde listelendi</span>');
    html = html.replace(/<img\b[^>]*\bsrc\s*=\s*["']\s*(?:https?:\/\/[^"']*|\s*)["'][^>]*>/gi,
      '<span class="cid-fallback">Dış görsel güvenlik nedeniyle gizlendi</span>');
    return html;
  }

  function wrapMailHtmlWithCsp(rawHtml) {
    const bg = state.darkMode ? '#15202A' : '#FFFFFF';
    const fg = state.darkMode ? '#EDF3F7' : '#0B1B24';
    const linkCol = state.darkMode ? '#67D3EB' : '#0F4C5C';
    const pillBg = state.darkMode ? 'rgba(255,255,255,0.06)' : '#F5F8FA';
    const pillBorder = state.darkMode ? 'rgba(255,255,255,0.12)' : '#CBD5E1';
    const pillFg = state.darkMode ? '#8FA5B5' : '#5A6F7D';
    const safeBody = sanitizeMailHtmlImages(rawHtml);

    return `<!DOCTYPE html>
<html lang="tr">
<head>
<meta charset="UTF-8" />
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:;" />
<style>
  body { margin: 14px 16px; font-family: 'Inter', 'Segoe UI', sans-serif; font-size: 13.5px; line-height: 1.65; color: ${fg}; background: ${bg}; word-break: break-word; }
  a { color: ${linkCol}; }
  img { max-width: 100%; height: auto; border-radius: 8px; }
  table { max-width: 100%; border-collapse: collapse; }
  .cid-fallback { display: inline-block; margin: 6px 0; padding: 5px 10px; border-radius: 8px; background: ${pillBg}; border: 1px solid ${pillBorder}; color: ${pillFg}; font-size: 12px; }
</style>
</head>
<body>${safeBody}</body>
</html>`;
  }

  async function selectMailMessage(m) {
    if (state.activeLockedThreadHash && state.activeLockedThreadHash !== m.threadIdHash) {
      releaseActiveMailLock();
    }

    state.selectedMailUid = m.uid;
    state.selectedMailObj = m;
    renderMailList();

    if (m.threadIdHash && !m.isSystemNotification) {
      state.activeLockedThreadHash = m.threadIdHash;
      invokeHost('acquireMailLock', { threadIdHash: m.threadIdHash }).then((lr) => {
        if (lr && lr.conflict) {
          if (state.activeLockedThreadHash === m.threadIdHash) {
            state.activeLockedThreadHash = '';
          }
          showToast(lr.message, true);
        }
      }).catch(() => {});
    }

    const detail = byId('mailDetailPane');
    const groupBanner = m.isGroupForwarded && m.groupWarning
      ? `<div class="group-guard-banner">${escapeHtml(m.groupWarning)}</div>`
      : '';

    const attsHtml = (m.attachments || []).length > 0
      ? `<div class="mail-att-box">
           <div class="drawer-kicker" style="margin-bottom:6px;">EKLİ DOSYALAR (${m.attachments.length})</div>
           <div class="att-chips-row">${m.attachments.map((a, i) => `
             <div class="att-chip">
               <span>${svgIco('paperclip', 'ico-xs')} ${escapeHtml(a.fileName)} (${Math.max(1, Math.round((a.sizeBytes || 0) / 1024))} KB)</span>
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
          <div class="section-sub" style="margin:0;">
            <strong>Kimden:</strong> ${escapeHtml(m.fromName)} &lt;${escapeHtml(m.fromAddress)}&gt; · ${escapeHtml(m.dateDisplay)}
            ${m.safeReplyRecipient ? `<br/><strong>Güvenli Yanıt Alıcısı:</strong> <code>${escapeHtml(m.safeReplyRecipient)}</code>` : ''}
          </div>
        </div>
        <div class="btn-group-wrap">
          <button type="button" class="btn btn-red btn-sm" id="mailAiDraftBtn">${svgIco('sparkles', 'ico-sm')}<span>KVKK Korumalı Taslak Üret</span></button>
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
      showToast('E-posta ve ekleri KVKK korumasıyla analiz ediliyor...');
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
    if (byId('emToneSelect')) byId('emToneSelect').value = ctx.tone || 'ogrenci';

    const gBanner = byId('emGroupGuardBanner');
    if (ctx.groupWarning) { gBanner.textContent = ctx.groupWarning; gBanner.style.display = 'block'; }
    else { gBanner.style.display = 'none'; }

    const sNotice = byId('emSpreadsheetNotice');
    if (ctx.spreadsheetNotice) { sNotice.textContent = ctx.spreadsheetNotice; sNotice.style.display = 'block'; }
    else { sNotice.style.display = 'none'; }

    byId('emailModalBackdrop').classList.add('open');
  }

  function closeEmailModal() {
    byId('emailModalBackdrop')?.classList.remove('open');
  }

  async function regenerateEmailDraftInModal() {
    const ctx = state.draftModalContext || {};
    const tone = byId('emToneSelect')?.value || 'ogrenci';
    showToast('Seçilen üslupla yeniden yazılıyor...');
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
      showToast('Taslak güncellendi.');
    } catch (err) {
      showToast(err.message, true);
    }
  }

  function applyLocalFillToDraftModal() {
    let body = byId('emBodyInput').value || '';
    const nm = byId('emFillName').value.trim();
    const no = byId('emFillNo').value.trim();
    if (nm) body = body.replace(/\[AD_SOYAD(?:_\d+)?\]/gi, nm);
    if (no) body = body.replace(/\[OGRENCI_NO(?:_\d+)?\]/gi, no);
    byId('emBodyInput').value = body;
    showToast('Yerel bilgiler taslağa yerleştirildi.');
  }

  async function copyDraftFromModalGuarded() {
    const text = `Konu: ${byId('emSubjectInput').value}\n\n${byId('emBodyInput').value}`;
    try {
      const res = await invokeHost('copyText', { text, enforceGuard: true });
      if (res.blocked) showToast(res.message, true);
      else showToast('Yanıt metni panoya kopyalandı.');
    } catch (err) {
      showToast('Kopyalama hatası: ' + err.message, true);
    }
  }

  async function saveGmailDraftAndOpenWebmail() {
    const ctx = state.draftModalContext || {};
    const to = byId('emToInput').value.trim();
    const subject = byId('emSubjectInput').value.trim();
    const body = byId('emBodyInput').value.trim();
    if (!body) return showToast('Taslak metni boş olamaz.', true);

    showToast('Gmail Taslağı kurumsal imzanızla kaydediliyor...');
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
        showToast(res.message);
        closeEmailModal();
      } else {
        showToast(res.message || 'Taslak kaydedilemedi.', true);
      }
    } catch (err) {
      showToast('Taslak hatası: ' + err.message, true);
    }
  }

  // =========================================================================
  // 4 Official Student Affairs Calculators (Focused Studio + Strict Validation)
  // =========================================================================
  function parseTrNumberStrict(val) {
    const clean = String(val ?? '').trim().replace(/\s+/g, '').replace(',', '.');
    if (!clean) return NaN;
    const n = Number(clean);
    return Number.isFinite(n) ? n : NaN;
  }

  function updateYatayFieldVisibility() {
    const type = byId('cYgType')?.value || 'EkMadde1';
    const isEk1 = type === 'EkMadde1';
    if (byId('cYgSemRow')) byId('cYgSemRow').style.display = isEk1 ? 'none' : 'block';
    if (byId('cYgGanoRow')) byId('cYgGanoRow').style.display = isEk1 ? 'none' : 'block';
    if (byId('cYgYksRow')) byId('cYgYksRow').style.display = isEk1 ? 'block' : 'none';
    if (byId('cYgBaseRow')) byId('cYgBaseRow').style.display = isEk1 ? 'block' : 'none';
    if (byId('cYgUsedBeforeWrap')) byId('cYgUsedBeforeWrap').style.display = isEk1 ? 'inline-flex' : 'none';
  }

  function getCurrentAcademicYear() {
    const now = new Date();
    return now.getMonth() >= 8 ? now.getFullYear() : now.getFullYear() - 1;
  }

  async function runCalcAzami() {
    const normalYears = parseTrNumberStrict(byId('cAzNormal').value);
    const entryYear = parseTrNumberStrict(byId('cAzEntry').value);
    const prepYearsSpent = parseTrNumberStrict(byId('cAzPrep').value);
    const frozenSemesters = parseTrNumberStrict(byId('cAzFrozen').value);
    const remainingFailedCourses = parseTrNumberStrict(byId('cAzFailed').value);

    if ([normalYears, entryYear, prepYearsSpent, frozenSemesters, remainingFailedCourses].some((n) => Number.isNaN(n))) {
      showToast('Lütfen Azami Süre alanlarına geçerli sayısal değerler girin.', true);
      return;
    }
    try {
      const res = await invokeHost('calculateAzamiSure', {
        normalYears,
        entryYear,
        currentAcademicYear: getCurrentAcademicYear(),
        prepYearsSpent,
        frozenSemesters,
        remainingFailedCourses
      });
      renderCalcResult('calcAzamiResult', res);
    } catch (err) {
      showToast('Hesaplama hatası: ' + err.message, true);
    }
  }

  async function runCalcBurs() {
    const normalYears = parseTrNumberStrict(byId('cBuNormal').value);
    const completedProgramYears = parseTrNumberStrict(byId('cBuCompleted').value);
    const prepYearsSpent = parseTrNumberStrict(byId('cBuPrep').value);

    if ([normalYears, completedProgramYears, prepYearsSpent].some((n) => Number.isNaN(n))) {
      showToast('Lütfen Burs Simülatörü alanlarına geçerli sayısal değerler girin.', true);
      return;
    }
    try {
      const res = await invokeHost('calculateBurs', {
        scholarshipType: byId('cBuType').value,
        normalYears,
        completedProgramYears,
        prepYearsSpent,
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
    const transferType = byId('cYgType').value;
    const totalProgramSemesters = parseTrNumberStrict(byId('cYgTotalSem')?.value);
    const isEk1 = transferType === 'EkMadde1';

    let currentSemester = 1;
    let gano4 = 3.0;
    let studentYksScore = 0;
    let targetBaseScore = 0;

    if (isEk1) {
      studentYksScore = parseTrNumberStrict(byId('cYgYks').value);
      targetBaseScore = parseTrNumberStrict(byId('cYgBase').value);
      if (Number.isNaN(studentYksScore) || Number.isNaN(targetBaseScore)) {
        showToast('Ek Madde-1 kontrolü için geçerli YKS ve hedef taban puanı girin.', true);
        return;
      }
    } else {
      currentSemester = parseTrNumberStrict(byId('cYgSem').value);
      gano4 = parseTrNumberStrict(byId('cYgGano').value);
      if (Number.isNaN(currentSemester) || Number.isNaN(gano4)) {
        showToast('GANO yatay geçiş kontrolü için geçerli yarıyıl ve GANO değeri girin.', true);
        return;
      }
    }

    try {
      const res = await invokeHost('calculateYatayGecis', {
        transferType,
        currentSemester,
        totalProgramSemesters: Number.isNaN(totalProgramSemesters) ? 8 : totalProgramSemesters,
        gano4,
        studentYksScore,
        targetBaseScore,
        usedEkMadde1Before: byId('cYgUsedBefore').checked,
        hasDisciplinaryPenalty: byId('cYgDisc').checked
      });
      renderCalcResult('calcYatayResult', res);
    } catch (err) {
      showToast('Hesaplama hatası: ' + err.message, true);
    }
  }

  async function runCalcYok() {
    const val = parseTrNumberStrict(byId('cYokVal').value);
    if (Number.isNaN(val)) {
      showToast('Lütfen dönüştürülecek geçerli bir not değeri girin (örn: 3,00 veya 76,66).', true);
      return;
    }
    try {
      const res = await invokeHost('convertYokGrade', {
        direction: byId('cYokDir').value,
        value: val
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
    box.innerHTML = `
      <div>
        <span class="calc-verdict ${badgeCls}">${escapeHtml(res.verdictBadge)}</span>
        <div style="font-family:var(--font-display);font-size:16px;font-weight:750;margin-bottom:8px;color:var(--ink);">${escapeHtml(res.summaryTitle)}</div>
        <div style="font-size:13px;line-height:1.58;color:var(--ink-secondary);">${renderMarkdownWithClickableCitations(res.explanationMarkdown || '', [])}</div>
        <ul class="calc-kv-list">${kvHtml}</ul>
        <div style="margin-top:12px;padding-top:10px;border-top:1px solid var(--card-border);display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap;">
          <small style="color:var(--fsm-muted);font-weight:600;">Dayanak: ${escapeHtml(res.legalBasis || '')}</small>
          <button type="button" class="btn btn-outline btn-xs calc-copy-btn">${svgIco('copy', 'ico-xs')}<span>Sonucu Kopyala</span></button>
        </div>
      </div>
    `;
    box.querySelector('.calc-copy-btn')?.addEventListener('click', async () => {
      try {
        const txt = `${res.calculatorName}\nKarar: ${res.summaryTitle}\n\n${stripMarkdownForEmail(res.explanationMarkdown || '')}\nDayanak: ${res.legalBasis}`;
        await invokeHost('copyText', { text: txt, enforceGuard: false });
        showToast('Hesaplama sonucu kopyalandı.');
      } catch (err) {
        showToast('Kopyalama hatası: ' + err.message, true);
      }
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
    const cal = (state.bootstrap?.calendar?.events || []).slice().sort((a, b) =>
      String(a.start_date || '').localeCompare(String(b.start_date || ''))
    );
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
          <div class="rail-date-t">${escapeHtml(decodeHtmlEntitiesDeep(a.title))}</div>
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
  // Announcements (Semantic Top Strip, Max 3 Cols, Clickable Cards)
  // =========================================================================
  function getBoardTone(board) {
    if (board === 'Öğrenci İşleri') return 'red';
    if (board === 'YÖK') return 'blue';
    if (board === 'Resmî Gazete') return 'gold';
    return 'petrol';
  }

  async function handleManualSyncAnnouncements() {
    showToast('Yükseköğretim duyuruları taranıyor...');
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

    const q = normalizeTr((byId('annSearchInput')?.value || '').trim());
    const filtered = items.filter((a) => {
      if (state.annBoard !== 'Tümü' && a.sourceBoard !== state.annBoard) return false;
      if (!q) return true;
      const cleanTitle = decodeHtmlEntitiesDeep(a.title);
      const cleanSum = decodeHtmlEntitiesDeep(a.summary);
      return normalizeTr(`${cleanTitle} ${cleanSum} ${a.sourceBoard}`).includes(q);
    });

    const grid = byId('annGrid');
    if (!grid) return;
    if (filtered.length === 0) {
      grid.innerHTML = `<div class="empty-state-box"><p>Bu filtrede duyuru bulunamadı.</p></div>`;
      return;
    }

    const frag = document.createDocumentFragment();
    filtered.forEach((a) => {
      const titleClean = decodeHtmlEntitiesDeep(a.title);
      const summaryClean = decodeHtmlEntitiesDeep(a.summary || '');
      const card = document.createElement('article');
      card.className = 'ann-card';
      card.dataset.board = a.sourceBoard || '';
      card.innerHTML = `
        <div class="ann-card-top">
          <span class="cat-badge" data-tone="${getBoardTone(a.sourceBoard)}">${escapeHtml(a.sourceBoard)}</span>
          <span class="ann-date">${escapeHtml(a.dateDisplay)}</span>
        </div>
        <h4>${escapeHtml(titleClean)}</h4>
        <p>${escapeHtml(truncateAtWord(summaryClean, 170))}</p>
        <div class="ann-card-foot">
          <button type="button" class="btn btn-teal btn-sm ann-open">Oku</button>
          <div class="btn-group-wrap">
            <button type="button" class="link-btn ann-ask">Asistana Sor</button>
            ${a.url ? `<button type="button" class="btn btn-outline btn-icon-xs ann-ext" title="Resmî sayfada aç">${svgIco('external', 'ico-xs')}</button>` : ''}
          </div>
        </div>
      `;
      card.addEventListener('click', (e) => {
        if (e.target.closest('button')) return;
        openAnnouncementDrawer(a);
      });
      card.querySelector('.ann-open')?.addEventListener('click', (e) => { e.stopPropagation(); openAnnouncementDrawer(a); });
      card.querySelector('.ann-ask')?.addEventListener('click', (e) => {
        e.stopPropagation();
        switchTab('asistan');
        byId('chatInput').value = `"${titleClean}" duyurusu hakkında önemli noktaları özetler misin?`;
        sendChatQuestion();
      });
      card.querySelector('.ann-ext')?.addEventListener('click', (e) => {
        e.stopPropagation();
        invokeHost('openUrl', { url: a.url }).catch(() => {});
      });
      frag.appendChild(card);
    });
    grid.innerHTML = '';
    grid.appendChild(frag);
  }

  function wrapAnnouncementHtmlSandboxed(item) {
    const bg = state.darkMode ? '#15202A' : '#FFFFFF';
    const fg = state.darkMode ? '#EDF3F7' : '#0B1B24';
    const border = state.darkMode ? 'rgba(255,255,255,0.12)' : '#CBD5E1';
    const thBg = state.darkMode ? '#111B24' : '#F5F8FA';
    const linkCol = state.darkMode ? '#67D3EB' : '#0F4C5C';

    const bodyHtml = item.htmlContent
      ? item.htmlContent
      : `<p>${escapeHtml(decodeHtmlEntitiesDeep(item.content || item.summary || '')).replace(/\n/g, '<br/>')}</p>`;

    const rawPdfUrls = Array.isArray(item.attachmentPdfUrls) && item.attachmentPdfUrls.length > 0
      ? item.attachmentPdfUrls
      : (Array.isArray(item.pdfLinks) ? item.pdfLinks : []);
    const safePdfUrls = rawPdfUrls.filter((u) => /^https?:\/\//i.test(String(u || '').trim()));

    const pdfLinksHtml = safePdfUrls.length > 0
      ? `<div class="ann-pdfs"><strong>Ekli Resmî PDF Belgeleri:</strong><ul>${safePdfUrls.map((u) => {
          const clean = String(u).trim();
          const lbl = clean.split('/').pop() || 'PDF Belgesi';
          return `<li><a href="${escapeHtml(clean)}" target="_blank" rel="noopener noreferrer">${escapeHtml(decodeURIComponentSafe(lbl))}</a></li>`;
        }).join('')}</ul></div>`
      : '';

    return `<!DOCTYPE html>
<html lang="tr">
<head>
<meta charset="UTF-8" />
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src https: http: data:;" />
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
    state.drawerCurrentAnnItem = item;
    setText('drawerCategory', `${item.sourceBoard} · ${item.dateDisplay}`);
    setText('drawerTitle', decodeHtmlEntitiesDeep(item.title));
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

  // =========================================================================
  // Mevzuat Kütüphanesi (5 Main Pills + Other Dropdown + Semantic Norm Colors)
  // =========================================================================
  function getDocNormKey(doc) {
    const hay = `${doc.normLevel || ''} ${doc.category || ''}`;
    if (/kanun|yök|üst mevzuat|resmî gazete/i.test(hay)) return 'kanun';
    if (/yönetmelik/i.test(hay)) return 'yonetmelik';
    if (/yönerge|usul|esas/i.test(hay)) return 'yonerge';
    return 'other';
  }

  function renderLibraryView() {
    const docs = state.bootstrap?.documents || [];
    const pills = byId('libCategoryPills');
    if (pills) {
      pills.innerHTML = LIB_MAIN_GROUPS.map((g) =>
        `<button type="button" class="cat-pill ${state.libMainGroup === g.id ? 'active' : ''}" data-g="${escapeHtml(g.id)}">${escapeHtml(g.label)}</button>`
      ).join('');
      pills.querySelectorAll('.cat-pill').forEach((btn) => btn.addEventListener('click', () => {
        state.libMainGroup = btn.dataset.g;
        state.libExactCategory = '';
        const otherSel = byId('libOtherCatSelect');
        if (otherSel) otherSel.value = '';
        renderLibraryView();
      }));
    }

    // Remaining sub-categories go into the clean 'Diğer Kategoriler ▾' dropdown
    const allCats = Array.from(new Set(docs.map((d) => d.category).filter(Boolean)));
    const otherCats = allCats.filter((c) => !LIB_MAIN_GROUPS.slice(1).some((g) => g.match(c)));
    const otherSel = byId('libOtherCatSelect');
    if (otherSel) {
      if (otherCats.length > 0) {
        otherSel.style.display = 'inline-block';
        otherSel.innerHTML = '<option value="">Diğer Kategoriler</option>' +
          otherCats.map((c) => `<option value="${escapeHtml(c)}" ${state.libExactCategory === c ? 'selected' : ''}>${escapeHtml(c)}</option>`).join('');
      } else {
        otherSel.style.display = 'none';
      }
    }

    const q = normalizeTr((byId('libSearchInput')?.value || '').trim());
    const activeGroupObj = LIB_MAIN_GROUPS.find((g) => g.id === state.libMainGroup);
    const filtered = docs.filter((d) => {
      if (state.libExactCategory) {
        if (d.category !== state.libExactCategory) return false;
      } else if (activeGroupObj && !activeGroupObj.match(d.category || '')) {
        return false;
      }
      if (!q) return true;
      return normalizeTr(`${d.title} ${d.category} ${d.summary}`).includes(q);
    });

    const grid = byId('libraryDocGrid');
    if (!grid) return;
    if (filtered.length === 0) {
      grid.innerHTML = `<div class="empty-state-box"><p>Aradığınız kritere uygun belge bulunamadı.</p></div>`;
      return;
    }

    const frag = document.createDocumentFragment();
    filtered.forEach((d) => {
      const card = document.createElement('article');
      card.className = 'doc-card';
      const displayType = String(d.fileType || '').toUpperCase() === 'MD' ? 'METİN' : String(d.fileType || 'BELGE').toUpperCase();
      const normKey = getDocNormKey(d);
      card.innerHTML = `
        <div class="doc-card-top">
          <span class="norm-pill" data-norm="${normKey}">${escapeHtml(d.normLevel || d.category)}</span>
          <span class="type-pill">${escapeHtml(displayType)}</span>
        </div>
        <h4>${escapeHtml(d.title)}</h4>
        <p>${escapeHtml(truncateAtWord(d.summary || '', 155))}</p>
        <div class="doc-card-meta">${d.pageCount || 1} sayfa · ${Math.max(1, Math.round((d.sizeBytes || 0) / 1024))} KB</div>
        <div class="doc-card-actions">
          <button type="button" class="btn btn-teal btn-sm doc-open-btn">Belgeyi Aç</button>
          <div class="btn-group-wrap">
            <button type="button" class="btn btn-outline btn-icon-xs doc-ext-btn" title="Dış programda aç">${svgIco('folder', 'ico-xs')}</button>
            ${d.sourceUrl ? `<button type="button" class="btn btn-outline btn-icon-xs doc-url-btn" title="Resmî link">${svgIco('external', 'ico-xs')}</button>` : ''}
          </div>
        </div>
      `;
      card.addEventListener('click', (e) => {
        if (e.target.closest('button')) return;
        openLibraryDoc(d.id);
      });
      card.querySelector('.doc-open-btn')?.addEventListener('click', (e) => { e.stopPropagation(); openLibraryDoc(d.id); });
      card.querySelector('.doc-ext-btn')?.addEventListener('click', (e) => { e.stopPropagation(); invokeHost('openDocumentExternal', { docId: d.id }).catch((err) => showToast(err.message, true)); });
      card.querySelector('.doc-url-btn')?.addEventListener('click', (e) => { e.stopPropagation(); invokeHost('openUrl', { url: d.sourceUrl }).catch(() => {}); });
      frag.appendChild(card);
    });
    grid.innerHTML = '';
    grid.appendChild(frag);
  }

  async function handleLibrarySearch() {
    renderLibraryView();
    const q = (byId('libSearchInput')?.value || '').trim();
    const banner = byId('libLiveSearchBanner');
    if (q.length < 3) { banner.style.display = 'none'; return; }
    try {
      const hits = await invokeHost('search', { query: q });
      if (!hits || hits.length === 0) { banner.style.display = 'none'; return; }
      banner.style.display = 'flex';
      banner.innerHTML = `<strong>${svgIco('search', 'ico-xs')} "${escapeHtml(q)}" için ${hits.length} canlı eşleşme:</strong> ` +
        hits.slice(0, 5).map((h) => `<button type="button" class="inline-cite-btn" data-docid="${escapeHtml(h.docId)}" data-kind="${escapeHtml(h.kind)}">${escapeHtml(decodeHtmlEntitiesDeep(h.title))}</button>`).join(' ');
      banner.querySelectorAll('.inline-cite-btn').forEach((b) => b.addEventListener('click', () => {
        if (b.dataset.kind === 'calendar') {
          switchTab('takvim');
        } else if (b.dataset.kind === 'announcement') {
          const ann = (state.bootstrap?.announcements || []).find((a) => a.id === b.dataset.docid);
          if (ann) openAnnouncementDrawer(ann);
          else switchTab('duyurular');
        } else {
          openLibraryDoc(b.dataset.docid);
        }
      }));
    } catch { banner.style.display = 'none'; }
  }

  async function openLibraryDoc(docId) {
    const doc = (state.bootstrap?.documents || []).find((d) => d.id === docId);
    if (!doc) return;
    state.drawerCurrentDocId = doc.id;
    state.drawerCurrentUrl = doc.sourceUrl || '';
    state.drawerCurrentAnnItem = null;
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
    state.drawerCurrentAnnItem = null;
    const frame = byId('drawerPdfFrame');
    if (frame) frame.src = 'about:blank';
    const annFrame = byId('drawerAnnFrame');
    if (annFrame) annFrame.srcdoc = '';
  }

  // =========================================================================
  // 2026–2027 Akademik Takvim (Single Strip + Petrol Table Header + Zebra)
  // =========================================================================
  function renderCalendarView() {
    const cal = state.bootstrap?.calendar;
    if (!cal) return;
    const allSorted = (cal.events || []).slice().sort((a, b) =>
      String(a.start_date || '').localeCompare(String(b.start_date || ''))
      || String(a.end_date || '').localeCompare(String(b.end_date || ''))
      || String(a.id || '').localeCompare(String(b.id || ''))
    );

    setText('calMetaLine', `Senato Kararı: ${cal.senate_decision || '30/07/2026-243/01'} · ${allSorted.length} resmî kayıt`);

    const periods = ['Tümü', ...Array.from(new Set(allSorted.map((e) => e.period)))];
    const pSel = byId('calPeriodSelect');
    if (pSel) {
      pSel.innerHTML = periods.map((p) =>
        `<option value="${escapeHtml(p)}" ${state.calPeriod === p ? 'selected' : ''}>${p === 'Tümü' ? 'Dönem: Tümü' : escapeHtml(p)}</option>`
      ).join('');
    }

    const showPast = byId('calShowPastToggle')?.checked === true;
    const levelF = byId('calLevelSelect')?.value || 'all';
    const audF = byId('calAudienceSelect')?.value || 'all';
    const q = normalizeTr((byId('calSearchInput')?.value || '').trim());
    const today = getLocalTodayIso();

    const rows = allSorted.filter((e) => {
      if (!showPast && (e.end_date || e.start_date || '') < today) return false;
      if (state.calPeriod !== 'Tümü' && e.period !== state.calPeriod) return false;
      const tNorm = normalizeTr(`${e.title} ${e.category} ${e.period}`);
      const titleNorm = normalizeTr(e.title);

      if (levelF === 'hazirlik' && !tNorm.includes('hazirlik') && !tNorm.includes('ingilizce') && !tNorm.includes('arapca') && !tNorm.includes('yabanci dil')) return false;
      if (levelF === 'lisansustu' && !tNorm.includes('lisansustu') && !tNorm.includes('enstitu') && !tNorm.includes('tez') && !tNorm.includes('doktora')) return false;
      if (levelF === 'lisans') {
        const explicitlySharedLisans = /\bon\s*lisans\b|\blisans\b(?!ustu)/i.test(tNorm);
        const onlyGradOrPrep = (tNorm.includes('lisansustu') || tNorm.includes('doktora') || tNorm.includes('enstitu') || tNorm.includes('tez') || tNorm.includes('hazirlik')) && !explicitlySharedLisans;
        if (onlyGradOrPrep) return false;
      }

      const isOidbInternal = /ust yazi|oidb|imzali sinav|teslim|komisyon|notlarin ilan|danisman.*onay/.test(titleNorm);
      if (audF === 'oidb' && !isOidbInternal) return false;
      if (audF === 'ogrenci' && isOidbInternal) return false;

      if (q && !tNorm.includes(q) && !normalizeTr(e.display_date || '').includes(q)) return false;
      return true;
    });

    state.lastFilteredCalEvents = rows;

    const tbody = byId('calTableBody');
    if (!tbody) return;
    if (rows.length === 0) {
      tbody.innerHTML = `<tr><td colspan="5" style="text-align:center;padding:24px;">Filtreye uygun takvim kaydı bulunamadı.</td></tr>`;
      return;
    }

    const frag = document.createDocumentFragment();
    rows.forEach((e) => {
      const tr = document.createElement('tr');
      const endDt = e.end_date || e.start_date;
      let statusHtml = '';
      if (endDt < today) statusHtml = '<span class="st-pill past">Tamamlandı</span>';
      else if (e.start_date <= today) statusHtml = '<span class="st-pill active">Devam Ediyor</span>';
      else {
        const days = diffDaysLocal(e.start_date, today);
        statusHtml = `<span class="st-pill ${days < 15 ? 'soon-hot' : 'soon'}">${days} gün kaldı</span>`;
      }
      tr.innerHTML = `<td><strong>${escapeHtml(e.display_date)}</strong></td><td>${escapeHtml(e.title)}</td><td>${escapeHtml(e.period)}</td><td>${statusHtml}</td><td><button type="button" class="btn btn-outline btn-xs ics-one">Takvime Ekle</button></td>`;
      tr.querySelector('.ics-one')?.addEventListener('click', async () => {
        try {
          const r = await invokeHost('saveIcsFile', { content: buildIcs([e]), fileName: `FSMVU_${e.start_date}.ics` });
          if (r && !r.cancelled) showToast('Takvim dosyası (.ics) kaydedildi.');
        } catch (err) {
          showToast('Takvim kaydı dışa aktarılamadı: ' + err.message, true);
        }
      });
      frag.appendChild(tr);
    });
    tbody.innerHTML = '';
    tbody.appendChild(frag);
  }

  async function exportFullCalendarIcs() {
    const events = (state.lastFilteredCalEvents && state.lastFilteredCalEvents.length > 0)
      ? state.lastFilteredCalEvents
      : (state.bootstrap?.calendar?.events || []);
    if (events.length === 0) return showToast('Dışa aktarılacak takvim kaydı bulunamadı.', true);
    try {
      const r = await invokeHost('saveIcsFile', { content: buildIcs(events), fileName: 'FSMVU_Akademik_Takvim_2026_2027.ics' });
      if (r && !r.cancelled) showToast(`${events.length} takvim kaydı .ics dosyasına kaydedildi.`);
    } catch (err) {
      showToast('Takvim dışa aktarılamadı: ' + err.message, true);
    }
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
      ? `Bağlı (${s.oAuthUserEmail}) · Son Ortak Drive Eşitlemesi: ${s.sharedDriveLastSyncAt || 'Hazır'}`
      : 'Ortak Drive eşitlemesi için E-Posta Merkezi sekmesinden veya üst bildirimden @fsm.edu.tr ile giriş yapın.');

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
      try {
        const r = await invokeHost('deleteUserDoc', { docId: b.dataset.id });
        if (r.bootstrap) applyBootstrap(r.bootstrap, false);
        showToast('Yerel belge silindi.');
      } catch (err) {
        showToast('Silme hatası: ' + err.message, true);
      }
    }));
  }

  function bindDropZone() {
    const dz = byId('fileDropZone');
    if (!dz) return;
    dz.addEventListener('click', () => byId('srcImportFilesBtn')?.click());
    dz.addEventListener('keydown', (e) => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        byId('srcImportFilesBtn')?.click();
      }
    });
    ['dragenter', 'dragover'].forEach((ev) => dz.addEventListener(ev, (e) => { e.preventDefault(); dz.classList.add('dragover'); }));
    ['dragleave', 'drop'].forEach((ev) => dz.addEventListener(ev, (e) => { e.preventDefault(); dz.classList.remove('dragover'); }));
    dz.addEventListener('drop', async (e) => {
      const files = Array.from(e.dataTransfer?.files || []);
      if (files.length === 0) return;
      const oversized = files.find((f) => f.size > 25 * 1024 * 1024);
      if (oversized) {
        showToast(`"${oversized.name}" dosyası 25 MB sınırını aşıyor.`, true);
        return;
      }
      try {
        const encoded = await Promise.all(files.map((f) => new Promise((res, rej) => {
          const fr = new FileReader();
          fr.onerror = () => rej(new Error(`Dosya okunamadı: ${f.name}`));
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
      setText('kvkkStats', `${res.maskedItemCount || 0} bilgi yerelde gizlendi (${(res.categoriesDetected || []).join(', ') || 'Temiz'}).`);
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
      if (res.guard && !res.guard.isClean) showToast(res.guard.warningMessage, true);
      else showToast('Gerçek veriler yerelde başarıyla yerleştirildi.');
    } catch (err) {
      showToast(err.message, true);
    }
  }

  // =========================================================================
  // Settings, Verified Updater & Visual Corporate Signature Studio
  // =========================================================================
  function populateSettingsForm(s, force = false) {
    if (force || !state.settingsDirty) {
      const normPerf = s.perfMode === 'full' ? 'standard' : (s.perfMode || state.perfMode || 'standard');
      if (byId('setPerfMode')) byId('setPerfMode').value = normPerf;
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

      setSignatureMode(state.sigUseImage);
    }
  }

  function setSignatureMode(useImage) {
    state.sigUseImage = !!useImage;
    byId('sigModeTemplateBtn')?.classList.toggle('active', !state.sigUseImage);
    byId('sigModeImageBtn')?.classList.toggle('active', state.sigUseImage);
    const tplWrap = byId('sigTemplateFieldsWrap');
    const imgWrap = byId('sigImageUploadWrap');
    if (tplWrap) tplWrap.style.display = state.sigUseImage ? 'none' : 'block';
    if (imgWrap) imgWrap.style.display = state.sigUseImage ? 'block' : 'none';
    updateSignatureImageUi();
    refreshCorporateSignaturePreview();
  }

  function updateSignatureImageUi() {
    const lbl = byId('sigImgFileLabel');
    const clr = byId('clearSigImgBtn');
    if (state.sigImageFileName) {
      if (lbl) lbl.textContent = `Seçili görsel: ${state.sigImageFileName}`;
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
        setSignatureMode(true);
        showToast('İmza görseli yüklendi. Kaydetmeyi unutmayın.');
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
      box.innerHTML = (r.html || '').replace(/cid:fsmvu_logo/g, 'assets/fsmvu-logo.png');
    } catch {}
  }

  async function handleSaveCorporateSignature() {
    try {
      const r = await invokeHost('saveSignatures', { staffSignature: collectSignatureProfileFromForm() });
      state.sigDirty = false;
      if (r.bootstrap) applyBootstrap(r.bootstrap, false);
      showToast('Kurumsal e-posta imzanız kaydedildi.');
    } catch (err) {
      showToast('İmza kaydedilemedi: ' + err.message, true);
    }
  }

  async function handleSaveSettings() {
    try {
      const perfMode = byId('setPerfMode')?.value || state.perfMode || 'standard';
      const payload = {
        perfMode,
        sidebarCollapsed: state.sidebarCollapsed,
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
      showToast('Ayarlarınız güvenle kaydedildi.');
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
          ? (s.groqModel || 'openai/gpt-oss-120b')
          : prov === 'openrouter'
            ? (s.openRouterModel || 'google/gemma-3-27b-it:free')
            : '';

      const r = await invokeHost('testAiConnection', {
        aiProvider: prov,
        newApiKey: byId('setApiKeyInput').value.trim(),
        model
      });
      box.textContent = (r.ok ? 'Doğrulandı: ' : 'Uyarı: ') + r.message;
    } catch (err) {
      box.textContent = 'Uyarı: ' + err.message;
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
      const r = await invokeHost('installUpdate', {});
      if (!r.ok) showToast(r.message || 'Güncelleme başlatılamadı.', true);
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
    const dot = byId('quotaModeDot');
    const track = byId('quotaBarTrack');
    const fill = byId('quotaBarFill');
    const link = byId('quotaRealLinkBtn');
    if (dot) dot.classList.remove('warn', 'full');

    if (!activeCloud || !q) {
      setText('quotaCompactText', 'Çevrimdışı');
      setText('quotaText', 'Çevrimdışı Mevzuat Arama ve Anlık Hazır Cevaplar Aktif');
      if (track) track.style.display = 'none';
      if (link) link.style.display = 'none';
      return;
    }
    const lastTok = (q.lastPromptTokens || 0) + (q.lastOutputTokens || 0);
    const pct = Math.min(100, Math.round((q.usedToday / Math.max(1, q.dailyLimit)) * 100));
    setText('quotaCompactText', `${q.usedToday}/${q.dailyLimit}`);
    setText('quotaText', `Bugün: ${q.usedToday}/${q.dailyLimit} mesaj · 1dk: ${q.usedLastMinute}/${q.rpmLimit} · Son yanıt: ${lastTok.toLocaleString('tr-TR')} birim · Yenilenme: ${q.resetCountdownText}`);
    if (dot) {
      if (q.isExhausted || pct >= 95) dot.classList.add('full');
      else if (pct >= 75) dot.classList.add('warn');
    }
    if (track && fill) {
      track.style.display = 'block';
      fill.style.width = `${pct}%`;
    }
    if (link) link.style.display = prov === 'gemini' ? 'inline-flex' : 'none';
  }

  // =========================================================================
  // KVKK-Safe Local Chat History Sessions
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
    const safeAnswer = (resp.maskedItemCount > 0 && resp.maskedAnswerMarkdown)
      ? resp.maskedAnswerMarkdown
      : stripPotentialPiiForStorage(resp.maskedAnswerMarkdown || resp.answerMarkdown || '');

    const compactResp = {
      answerMarkdown: safeAnswer,
      maskedAnswerMarkdown: safeAnswer,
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

  let _entityDecoderEl = null;
  function decodeHtmlEntitiesDeep(str) {
    let cur = String(str ?? '');
    if (!cur || cur.indexOf('&') === -1) return cur;
    if (!_entityDecoderEl) _entityDecoderEl = document.createElement('textarea');
    for (let i = 0; i < 3; i++) {
      _entityDecoderEl.innerHTML = cur;
      const decoded = _entityDecoderEl.value;
      if (decoded === cur) break;
      cur = decoded;
    }
    return cur.replace(/\u00a0/g, ' ').replace(/\s+/g, ' ').trim();
  }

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
    const terms = Array.from(new Set(
      (query || '').split(/\s+/).map((t) => t.trim()).filter((t) => t.length >= 3)
    )).slice(0, 6);
    if (terms.length === 0) return escapedText;
    const pattern = terms.map((t) => t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|');
    const rx = new RegExp(`(${pattern})`, 'gi');
    return escapedText.replace(rx, '<mark>$1</mark>');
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
