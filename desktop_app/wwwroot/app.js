/* FSMVU Ogrenci Isleri Mevzuat Asistani v1.0 — Full Mail + AI + Auto-Update UI Controller */
(() => {
  "use strict";

  const GEMINI_PRESETS = new Set([
    "gemini-3.5-flash-lite", "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.6-flash", "gemini-3.1-flash-lite"
  ]);

  const state = {
    bootstrap: null,
    activeTab: "asistan",
    audience: "personel",
    chatHistory: [],
    sessions: [],
    activeSessionId: null,
    attachedImage: null,
    libCategory: "Tümü",
    annBoard: "Tümü",
    calPeriod: "Tümü",
    calShowPast: false,
    activeDrawerDoc: null,
    // Mail Client State
    mailFolder: "inbox",
    emails: [],
    mailCategory: "Tümü",
    selectedEmail: null,
    emailModalContext: null,
    outboundAttachments: [], // [{ path, name, sizeBytes }]
    inlineOutboundAttachments: [],
    pendingSigImagePath: "",
    pendingSigHtml: "",
    mailLiveConnected: false,
    lastMailFetchAt: 0,
    // Local RAM-only KVKK vault
    kvkkVault: {},
    availableUpdate: null,
    pendingRequests: new Map(),
    reqSeq: 1
  };

  const STARTER_PROMPTS = {
    personel: [
      "Azami süresini dolduran öğrenciye verilecek 1. ve 2. ek sınav şartları nelerdir?",
      "Kurum içi yatay geçişte öğrencinin mevcut giriş bursu devam eder mi?",
      "Bütünleme sınavına kimler girebilir ve başarı notu nasıl hesaplanır?",
      "Çift Anadal (ÇAP) başvurusunda minimum GANO, başarı dilimi ve ücret şartları nelerdir?",
      "Kayıt dondurma süresi en fazla ne kadardır ve burs süresini etkiler mi?",
      "Son Öğrenci İşleri duyurularında sınav ve kayıtla ilgili neler var?"
    ],
    ogrenci: [
      "Derslere devam zorunluluğu teorik ve uygulamalı derslerde yüzde kaçtır?",
      "2026–2027 Güz ve Bahar yarıyılı final ve bütünleme tarihleri ne zaman?",
      "Yaz okulunda ders almak zorunlu mu ve ücret nasıl hesaplanır?",
      "İngilizce veya Arapça hazırlık sınıfı muafiyet şartları nelerdir?",
      "Burslarım hangi durumlarda kesilir?",
      "Merkezi yerleştirme puanıyla (Ek Madde 1) başka bölüme nasıl geçebilirim?"
    ]
  };

  const TAB_TITLES = {
    asistan: "Yapay Zekâ Mevzuat Asistanı",
    eposta: "Kurumsal E-Posta Merkezi (@fsm.edu.tr)",
    duyurular: "Güncel FSMVÜ Duyuruları",
    kutuphane: "Mevzuat ve Kılavuz Kütüphanesi",
    takvim: "2026–2027 Akademik Takvim",
    kaynaklar: "Kaynak Ekle ve Güncelle",
    kvkk: "KVKK Veri Gizle ve Geri Doldur",
    ayarlar: "Ayarlar ve İmza Yönetimi"
  };

  // =========================================================================
  // WebView2 Native Bridge
  // =========================================================================
  function callHost(action, payload = {}) {
    return new Promise((resolve, reject) => {
      if (!window.chrome || !window.chrome.webview) {
        reject(new Error("Masaüstü köprüsü bulunamadı."));
        return;
      }
      const requestId = `req_${state.reqSeq++}_${Date.now()}`;
      state.pendingRequests.set(requestId, { resolve, reject });
      window.chrome.webview.postMessage({ requestId, action, payload });
    });
  }

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener("message", (event) => {
      const msg = event.data;
      if (!msg) return;
      if (msg.type === "navigateTab" && msg.tab) { switchTab(msg.tab); return; }
      if (msg.type === "announcementsUpdated" && msg.bootstrap) {
        applyBootstrap(msg.bootstrap);
        if (msg.added > 0) showToast(`📢 ${msg.message || `${msg.added} yeni resmî kayıt otomatik eklendi.`}`);
        return;
      }
      if (msg.type === "mailLiveDelta") {
        handleMailLiveDelta(msg);
        return;
      }
      if (msg.type === "updateAvailable" && msg.update) { showUpdateBanner(msg.update); return; }
      if (msg.type === "updateProgress") {
        document.getElementById("updateProgressWrap").style.display = "flex";
        document.getElementById("updateProgressFill").style.width = `${msg.percent || 0}%`;
        const mbPart = msg.totalMb > 0 ? ` (${msg.downloadedMb}/${msg.totalMb} MB)` : "";
        document.getElementById("updateProgressText").textContent = `${msg.status || "İndiriliyor..."} %${msg.percent || 0}${mbPart}`;
        return;
      }
      if (msg.type === "response" && msg.requestId) {
        const pending = state.pendingRequests.get(msg.requestId);
        if (!pending) return;
        state.pendingRequests.delete(msg.requestId);
        if (msg.ok) pending.resolve(msg.data);
        else pending.reject(new Error(msg.error || "Bilinmeyen hata"));
      }
    });
  }

  // =========================================================================
  // Helpers
  // =========================================================================
  function normTR(str) {
    return (str || "").toLocaleLowerCase("tr-TR")
      .replace(/ç/g, "c").replace(/ğ/g, "g").replace(/ı/g, "i")
      .replace(/ö/g, "o").replace(/ş/g, "s").replace(/ü/g, "u").replace(/\u0307/g, "");
  }

  function escHtml(s) {
    return String(s ?? "")
      .replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
  }

  function formatSize(bytes) {
    if (!bytes || bytes <= 0) return "";
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1048576) return `${Math.round(bytes / 1024)} KB`;
    return `${(bytes / 1048576).toFixed(1)} MB`;
  }

  let toastTimer = null;
  function showToast(msg) {
    const el = document.getElementById("toastBox");
    el.textContent = msg;
    el.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.remove("show"), 3500);
  }

  function renderSimpleMarkdown(md) {
    const lines = String(md || "").replace(/\r\n/g, "\n").split("\n");
    let html = "", inList = false;
    const fmt = (txt) => escHtml(txt)
      .replace(/\*\*(.+?)\*\*/g, "<strong>$1</strong>")
      .replace(/\*(.+?)\*/g, "<em>$1</em>")
      .replace(/`([^`]+)`/g, "<code>$1</code>");

    for (const rawLine of lines) {
      const line = rawLine.trim();
      if (!line) { if (inList) { html += "</ul>"; inList = false; } continue; }
      if (line === "---") { if (inList) { html += "</ul>"; inList = false; } html += "<hr />"; }
      else if (line.startsWith("### ")) { if (inList) { html += "</ul>"; inList = false; } html += `<h3>${fmt(line.slice(4))}</h3>`; }
      else if (line.startsWith("## ")) { if (inList) { html += "</ul>"; inList = false; } html += `<h3>${fmt(line.slice(3))}</h3>`; }
      else if (line.startsWith("> ")) { if (inList) { html += "</ul>"; inList = false; } html += `<blockquote>${fmt(line.slice(2))}</blockquote>`; }
      else if (line.startsWith("- ") || line.startsWith("* ")) {
        if (!inList) { html += "<ul>"; inList = true; }
        html += `<li>${fmt(line.slice(2))}</li>`;
      } else {
        if (inList) { html += "</ul>"; inList = false; }
        html += `<p>${fmt(line)}</p>`;
      }
    }
    if (inList) html += "</ul>";
    return html;
  }

  // =========================================================================
  // Navigation & Bootstrap
  // =========================================================================
  function switchTab(tabId) {
    state.activeTab = tabId;
    document.querySelectorAll(".side-nav-btn").forEach((b) => b.classList.toggle("active", b.dataset.tab === tabId));
    document.querySelectorAll(".view-panel").forEach((p) => p.classList.toggle("active", p.id === `view-${tabId}`));
    document.getElementById("topbarHeading").textContent = TAB_TITLES[tabId] || "FSMVÜ Mevzuat Asistanı";

    // Only show Chat History & New Chat controls on the Chat tab
    const chatCtrls = document.getElementById("topbarChatControls");
    if (chatCtrls) chatCtrls.style.display = tabId === "asistan" ? "inline-flex" : "none";

    if (tabId === "eposta" && state.bootstrap?.settings?.mailAddress && state.bootstrap?.settings?.hasMailPassword) {
      if (state.emails.length === 0) {
        fetchCurrentMailFolder({ silent: false });
      } else if (state.mailFolder === "inbox" && Date.now() - state.lastMailFetchAt > 25000) {
        fetchCurrentMailFolder({ silent: true });
      }
    }
  }

  function formatShortEngineTitle(cfg) {
    const p = cfg.aiProvider || "local";
    if (p === "gemini") {
      const m = cfg.geminiModel || "gemini-3.5-flash-lite";
      return m.replace(/^gemini-/i, "Gemini ").replace(/-/g, " ").replace(/\b\w/g, (c) => c.toUpperCase());
    }
    if (p === "groq") return "Groq AI";
    if (p === "openrouter") return "OpenRouter AI";
    if (p === "ollama") return `Ollama (${cfg.ollamaModel || "Yerel"})`;
    return "Dahili Motor";
  }

  function applyBootstrap(data) {
    state.bootstrap = data;
    const st = data.stats || {};
    const cfg = data.settings || {};

    document.getElementById("navDocCount").textContent = st.totalDocs ?? 0;
    document.getElementById("navCalCount").textContent = st.calendarCount ?? 0;
    document.getElementById("navAnnCount").textContent = st.announcementCount ?? 0;
    document.getElementById("wDocs").textContent = st.totalDocs ?? 0;
    document.getElementById("wAnns").textContent = st.announcementCount ?? 0;
    document.getElementById("wCal").textContent = st.calendarCount ?? 0;
    document.getElementById("wFaqs").textContent = st.faqCount ?? 0;

    const isCloud = (cfg.aiProvider || "local") !== "local" && (cfg.aiProvider === "ollama" || cfg.hasApiKey);
    document.getElementById("engineStatusTitle").textContent = formatShortEngineTitle(cfg);
    document.getElementById("engineStatusSub").textContent = isCloud ? "0 TL Ücretsiz Katman · Aktif" : "0 TL · Çevrimdışı Hazır";

    renderQuotaStrip(data.quota, cfg);

    // Mail connection badge & auto-collapse drawer if connected
    document.getElementById("mailAddrInput").value = cfg.mailAddress || "";
    const mailPill = document.getElementById("mailConnStatusPill");
    if (cfg.mailAddress && cfg.hasMailPassword) {
      mailPill.textContent = state.mailLiveConnected ? `🟢 ${cfg.mailAddress} · Canlı Dinleniyor` : `● ${cfg.mailAddress}`;
      mailPill.classList.add("connected");
      document.getElementById("mailSetupDrawer").style.display = "none";
    } else {
      mailPill.textContent = "Bağlı Değil";
      mailPill.classList.remove("connected");
    }

    // Settings Form
    document.getElementById("setAiProvider").value = cfg.aiProvider || "local";
    document.getElementById("setOllamaUrl").value = cfg.ollamaUrl || "http://localhost:11434";
    document.getElementById("setAutoSyncAnn").checked = cfg.autoSyncAnnouncements !== false;
    document.getElementById("setAutoCheckUpdates").checked = cfg.autoCheckUpdates !== false;
    document.getElementById("setGithubRepo").value = cfg.githubRepo || "mrmahmutgok/fsmvu-mevzuat-asistani";
    document.getElementById("sidebarVersion").textContent = `v${data.appVersion || "1.0.0"} · KVKK Korumalı`;
    document.getElementById("updateCheckStatusText").textContent = `Mevcut sürüm: v${data.appVersion || "1.0.0"}`;
    document.getElementById("setMinimizeToTray").checked = cfg.minimizeToTrayOnClose !== false;
    document.getElementById("setApiKeyInput").value = "";
    document.getElementById("setApiKeyStatus").textContent = cfg.hasApiKey
      ? `Kayıtlı şifreli anahtar mevcut (${cfg.apiKeyMasked})`
      : "Kayıtlı anahtar yok — Dahili çevrimdışı motor her zaman çalışır.";
    syncProviderFormFields();

    // Render all views
    renderStarterPrompts();
    renderRailUpcomingDates();
    renderRailLatestAnnouncements();
    renderAnnouncements();
    renderLibrary();
    renderCalendar();
    renderUserDocsList();
    renderKvkkVaultFields();
    renderSignaturesManager();
    populateSignatureDropdown(document.getElementById("emSignatureSelect"));
  }

  function showUpdateBanner(u) {
    state.availableUpdate = u;
    document.getElementById("updateBannerTitle").textContent = `v${u.latestVersion} sürümü hazır (Mevcut: v${u.currentVersion})`;
    const firstNote = String(u.releaseNotes || "").replace(/\r\n/g, " ").replace(/[#*`]/g, "").trim();
    document.getElementById("updateBannerNotes").textContent = firstNote ? `— ${firstNote.slice(0, 110)}${firstNote.length > 110 ? "…" : ""}` : "";
    document.getElementById("updateBanner").style.display = "flex";
  }

  function renderQuotaStrip(q, cfg) {
    const provider = (cfg?.aiProvider || "local").toLowerCase();
    const isCloud = provider !== "local" && (provider === "ollama" || cfg?.hasApiKey);
    const dot = document.getElementById("quotaModeDot");
    const txt = document.getElementById("quotaText");
    const barTrack = document.getElementById("quotaBarTrack");
    const barFill = document.getElementById("quotaBarFill");
    const realLink = document.getElementById("quotaRealLinkBtn");
    const connectBtn = document.getElementById("quotaConnectApiBtn");

    if (!isCloud || provider === "ollama") {
      dot.className = "quota-mode-dot";
      txt.textContent = provider === "ollama" ? `Yerel Ollama (${cfg.ollamaModel}) · Sınırsız` : "Dahili Çevrimdışı Motor · Sınırsız (0 TL)";
      barTrack.style.display = "none";
      realLink.style.display = "none";
      connectBtn.style.display = "inline";
      return;
    }

    connectBtn.style.display = "none";
    realLink.style.display = provider === "gemini" ? "inline" : "none";
    barTrack.style.display = "block";

    const used = q?.usedToday ?? 0, limit = q?.dailyLimit ?? 500;
    const rpm = q?.usedLastMinute ?? 0, rpmLim = q?.rpmLimit ?? 15;
    const lastTok = (q?.lastPromptTokens ?? 0) + (q?.lastOutputTokens ?? 0);
    const pct = Math.min(100, Math.round((used / Math.max(1, limit)) * 100));

    barFill.style.width = `${Math.max(3, pct)}%`;
    if (q?.rateLimitedNow || pct >= 90) { dot.className = "quota-mode-dot full"; barFill.style.background = "#F5333F"; }
    else if (pct >= 65) { dot.className = "quota-mode-dot warn"; barFill.style.background = "#EAB308"; }
    else { dot.className = "quota-mode-dot"; barFill.style.background = "#2F9E44"; }

    const tokPart = lastTok > 0 ? ` · Son: ${lastTok.toLocaleString("tr-TR")} token` : "";
    const resetPart = q?.resetCountdownText ? ` · Sıfırlanma: ${q.resetCountdownText}` : "";
    txt.textContent = `Bugün: ${used}/${limit} mesaj · 1dk: ${rpm}/${rpmLim}${tokPart}${resetPart}`;
  }

  // =========================================================================
  // Signature Manager (User-Controlled — No Forced Default Signature!)
  // =========================================================================
  function getSignatures() { return state.bootstrap?.settings?.signatures || []; }
  function getDefaultSigId() { return state.bootstrap?.settings?.defaultSignatureId || ""; }

  function populateSignatureDropdown(selectEl, selectedId = null) {
    if (!selectEl) return;
    const sigs = getSignatures();
    const defId = selectedId !== null ? selectedId : getDefaultSigId();
    const opts = [`<option value="none" ${!defId || defId === "none" ? "selected" : ""}>İmzasız Gönder</option>`];
    for (const s of sigs) {
      const star = s.id === getDefaultSigId() ? " ★ (Varsayılan)" : "";
      const imgTag = s.imagePath ? " 🖼️" : "";
      opts.push(`<option value="${escHtml(s.id)}" ${s.id === defId ? "selected" : ""}>${escHtml(s.name)}${imgTag}${star}</option>`);
    }
    selectEl.innerHTML = opts.join("");
  }

  function renderSignaturesManager() {
    const box = document.getElementById("signaturesListBox");
    if (!box) return;
    const sigs = getSignatures();
    const defId = getDefaultSigId();

    if (sigs.length === 0) {
      box.innerHTML = `<div class="field-hint">Henüz kayıtlı imzanız yok. Yukarıdan <strong>Gönderilmiş Maillerimden İmzamı Çek</strong>'e basabilir veya kendi metin/görsel imzanızı ekleyebilirsiniz.</div>`;
      return;
    }

    box.innerHTML = sigs.map((s) => {
      const imgName = s.imagePath ? s.imagePath.split(/[\\/]/).pop() : "";
      const imgPrev = imgName ? `<img src="https://imzalar.fsmvu.local/${encodeURIComponent(imgName)}" class="sig-thumb-img" alt="İmza görseli" />` : "";
      return `
      <div class="user-doc-row">
        <div style="min-width:0;flex:1;">
          <div style="display:flex;align-items:center;gap:7px;">
            <span class="user-doc-title">${escHtml(s.name)}</span>
            ${s.id === defId ? `<span class="sig-row-badge">Varsayılan</span>` : ""}
            ${s.imagePath ? `<span class="doc-cat-tag">🖼️ Görsel Ekli</span>` : ""}
          </div>
          ${s.textBody ? `<div class="user-doc-meta" style="white-space:pre-line;margin-top:3px;">${escHtml((s.textBody || "").slice(0, 140))}${(s.textBody || "").length > 140 ? "…" : ""}</div>` : ""}
          ${imgPrev}
        </div>
        <div class="btn-group-wrap">
          ${s.id !== defId ? `<button type="button" class="btn btn-teal-soft btn-sm sig-def-btn" data-id="${escHtml(s.id)}">Varsayılan Yap</button>` : `<button type="button" class="btn btn-outline btn-sm sig-undef-btn">Varsayılanı Kaldır</button>`}
          <button type="button" class="btn btn-outline btn-sm sig-del-btn" data-id="${escHtml(s.id)}">Sil</button>
        </div>
      </div>`;
    }).join("");

    box.querySelectorAll(".sig-def-btn").forEach((b) => b.addEventListener("click", async () => {
      const res = await callHost("saveSignatures", { signatures: sigs, defaultSignatureId: b.dataset.id });
      if (res.bootstrap) applyBootstrap(res.bootstrap);
      showToast("Varsayılan imza güncellendi.");
    }));
    box.querySelectorAll(".sig-undef-btn").forEach((b) => b.addEventListener("click", async () => {
      const res = await callHost("saveSignatures", { signatures: sigs, defaultSignatureId: "" });
      if (res.bootstrap) applyBootstrap(res.bootstrap);
      showToast("Varsayılan imza kaldırıldı (e-postalar seçmediğiniz sürece imzasız gider).");
    }));
    box.querySelectorAll(".sig-del-btn").forEach((b) => b.addEventListener("click", async () => {
      const next = sigs.filter((x) => x.id !== b.dataset.id);
      const nextDef = defId === b.dataset.id ? "" : defId;
      const res = await callHost("saveSignatures", { signatures: next, defaultSignatureId: nextDef });
      if (res.bootstrap) applyBootstrap(res.bootstrap);
      showToast("İmza silindi.");
    }));
  }

  // =========================================================================
  // Chat History & Chatbot
  // =========================================================================
  function loadChatSessions() {
    try { state.sessions = JSON.parse(localStorage.getItem("fsmvu_chat_sessions_v2") || "[]"); }
    catch { state.sessions = []; }
    renderSessionDropdown();
  }

  function saveCurrentSession() {
    if (state.chatHistory.length === 0) return;
    const firstUser = state.chatHistory.find((m) => m.role === "user")?.content || "Sohbet";
    const title = firstUser.slice(0, 42) + (firstUser.length > 42 ? "…" : "");
    if (!state.activeSessionId) state.activeSessionId = `s_${Date.now()}`;
    const idx = state.sessions.findIndex((s) => s.id === state.activeSessionId);
    const entry = { id: state.activeSessionId, title, updatedAt: Date.now(), turns: state.chatHistory.slice(-24) };
    if (idx >= 0) state.sessions[idx] = entry; else state.sessions.unshift(entry);
    state.sessions = state.sessions.slice(0, 15);
    try { localStorage.setItem("fsmvu_chat_sessions_v2", JSON.stringify(state.sessions)); } catch { }
    renderSessionDropdown();
  }

  function renderSessionDropdown() {
    const sel = document.getElementById("chatHistorySelect");
    const opts = [`<option value="">Sohbet Geçmişi</option>`];
    for (const s of state.sessions) {
      opts.push(`<option value="${escHtml(s.id)}" ${s.id === state.activeSessionId ? "selected" : ""}>${escHtml(s.title)}</option>`);
    }
    sel.innerHTML = opts.join("");
    const clrBtn = document.getElementById("topClearSessionBtn");
    if (clrBtn) clrBtn.style.display = state.activeSessionId ? "inline-flex" : "none";
  }

  function restoreSessionById(id) {
    const s = state.sessions.find((x) => x.id === id);
    if (!s) return;
    state.activeSessionId = s.id;
    state.chatHistory = [...s.turns];
    const container = document.getElementById("chatMessages");
    const welcome = document.getElementById("chatWelcome");
    container.querySelectorAll(".msg-row").forEach((el) => el.remove());
    if (welcome) welcome.style.display = "none";
    let lastQ = "";
    for (const t of state.chatHistory) {
      if (t.role === "user") { lastQ = t.content; appendUserBubble(t.content, null); }
      else appendAssistantBubble({ answerMarkdown: t.content, modeLabel: "Kayıtlı Sohbet", citations: [], followUps: [] }, lastQ);
    }
  }

  function renderStarterPrompts() {
    const grid = document.getElementById("starterPromptGrid");
    const list = STARTER_PROMPTS[state.audience] || STARTER_PROMPTS.personel;
    grid.innerHTML = list.map((q) => `<button type="button" class="starter-card">${escHtml(q)}</button>`).join("");
    grid.querySelectorAll(".starter-card").forEach((btn) =>
      btn.addEventListener("click", () => sendChatMessage(btn.textContent)));
  }

  async function sendChatMessage(rawText) {
    const question = (rawText || "").trim();
    const img = state.attachedImage;
    if (!question && !img) return;
    const welcome = document.getElementById("chatWelcome");
    if (welcome) welcome.style.display = "none";

    const input = document.getElementById("chatInput");
    input.value = "";
    autoResizeTextarea(input);
    clearAttachedImage();

    appendUserBubble(question || "Ekran görüntüsü analizi istendi.", img?.dataUrl || null);
    const loadingRow = appendTypingBubble(!!img);
    const sendBtn = document.getElementById("chatSendBtn");
    sendBtn.disabled = true;

    try {
      const resp = await callHost("chatAsk", {
        question, history: state.chatHistory.slice(-6),
        imageBase64: img?.dataUrl || null, imageMimeType: img?.mimeType || null
      });
      loadingRow.remove();
      appendAssistantBubble(resp, question || "Ekran görüntüsü talebi");
      state.chatHistory.push({ role: "user", content: question || "[Ekran Görüntüsü]" });
      state.chatHistory.push({ role: "assistant", content: resp.answerMarkdown || "" });
      // Do not clutter chat history with casual 1-turn greetings
      if (!resp.isSmallTalk || state.chatHistory.length > 2) saveCurrentSession();
      if (resp.quota) renderQuotaStrip(resp.quota, state.bootstrap?.settings);
    } catch (err) {
      loadingRow.remove();
      appendAssistantBubble({ answerMarkdown: `Hata: \`${err.message}\``, modeLabel: "Hata", citations: [], followUps: [] }, question);
    } finally {
      sendBtn.disabled = false;
      input.focus();
    }
  }

  function appendUserBubble(text, imgDataUrl) {
    const container = document.getElementById("chatMessages");
    const row = document.createElement("div");
    row.className = "msg-row user";
    const imgHtml = imgDataUrl ? `<img src="${imgDataUrl}" class="user-sent-thumb" alt="Ekli görsel" />` : "";
    row.innerHTML = `<div class="msg-avatar">SİZ</div><div class="msg-bubble">${imgHtml}${escHtml(text)}</div>`;
    container.appendChild(row);
    container.scrollTop = container.scrollHeight;
  }

  function appendTypingBubble(hasImg) {
    const container = document.getElementById("chatMessages");
    const row = document.createElement("div");
    row.className = "msg-row assistant";
    row.innerHTML = `<div class="msg-avatar"><img src="assets/fsmvu-logo.png" alt="FSMVÜ" /></div>
      <div class="msg-bubble"><div class="typing-dots"><span></span><span></span><span></span></div>
      <div style="font-size:12px;color:#64748B;margin-top:4px;">${hasImg ? "Ekran görüntüsü okunuyor ve mevzuatla karşılaştırılıyor..." : "FSMVÜ mevzuatı, güncel duyurular ve takvim taranıyor..."}</div></div>`;
    container.appendChild(row);
    container.scrollTop = container.scrollHeight;
    return row;
  }

  function appendAssistantBubble(resp, originalQuestion) {
    const container = document.getElementById("chatMessages");
    const row = document.createElement("div");
    row.className = "msg-row assistant";

    // Defensive frontend dedup too
    const rawCites = resp.citations || [];
    const seenC = new Set();
    const citations = rawCites.filter((c) => {
      const k = c.fileType === "PDF" ? `${c.docId}:p${c.page}` : c.docId;
      if (seenC.has(k)) return false;
      seenC.add(k); return true;
    });

    const citeHtml = citations.length > 0
      ? `<div class="citations-block"><div class="citations-title">Dayanak Kaynaklar</div><div class="citations-grid">
           ${citations.map((c, idx) => `<button type="button" class="citation-chip" data-cite-idx="${idx}">
             <span class="cite-tag ${c.isAnnouncement ? "ann" : ""}">${escHtml(c.fileType || "PDF")}</span>
             <span>${escHtml(c.title)}${c.fileType === "PDF" ? ` (s.${c.page})` : ""}</span></button>`).join("")}
         </div></div>` : "";

    const followHtml = (resp.followUps || []).length > 0
      ? `<div class="followup-row">${resp.followUps.map((f) => `<button type="button" class="followup-chip">${escHtml(f)}</button>`).join("")}</div>` : "";
    const fallbackHtml = resp.fallbackNotice ? `<div class="fallback-notice">${escHtml(resp.fallbackNotice)}</div>` : "";
    const hasMaskedTokens = /\[[A-Z0-9_]{3,24}\]|XXXXX/.test(resp.answerMarkdown || "");

    const actionsHtml = resp.isSmallTalk ? "" : `
      <div class="msg-actions-bar">
        <button type="button" class="btn btn-outline btn-sm btn-copy-ans">Kopyala</button>
        <button type="button" class="btn btn-teal-soft btn-sm btn-draft-mail">✉️ E-Posta Yanıtı Hazırla</button>
        ${hasMaskedTokens ? `<button type="button" class="btn btn-outline btn-sm btn-restore-kvkk">🔓 Verileri Geri Doldur</button>` : ""}
      </div>`;

    row.innerHTML = `<div class="msg-avatar"><img src="assets/fsmvu-logo.png" alt="FSMVÜ" /></div>
      <div class="msg-bubble">
        <div class="msg-meta"><span class="mode-badge">${escHtml(resp.modeLabel || "FSMVÜ Asistanı")}</span><span>${new Date().toLocaleTimeString("tr-TR", { hour: "2-digit", minute: "2-digit" })}</span></div>
        ${fallbackHtml}<div class="msg-markdown">${renderSimpleMarkdown(resp.answerMarkdown)}</div>${citeHtml}${actionsHtml}${followHtml}
      </div>`;

    row.querySelectorAll(".citation-chip").forEach((btn) =>
      btn.addEventListener("click", () => { const c = citations[Number(btn.dataset.citeIdx)]; if (c) openDocumentDrawer(c.docId, c.page || 1); }));
    row.querySelector(".btn-copy-ans")?.addEventListener("click", async () => { await callHost("copyText", { text: resp.answerMarkdown || "" }); showToast("Yanıt kopyalandı."); });
    row.querySelector(".btn-draft-mail")?.addEventListener("click", () => {
      openEmailComposerModal({
        heading: "E-Posta Yanıtı Hazırla", to: state.kvkkVault["[EPOSTA]"] || "",
        subject: originalQuestion.slice(0, 80), incomingMessage: originalQuestion,
        senderName: state.kvkkVault["[AD_SOYAD]"] || "", existingAnswer: resp.answerMarkdown || "", autoGenerate: true
      });
    });
    row.querySelector(".btn-restore-kvkk")?.addEventListener("click", () => {
      document.getElementById("kvkkMaskedReplyInput").value = resp.answerMarkdown || "";
      switchTab("kvkk"); applyLocalKvkkRestore(); showToast("Yanıt KVKK Geri Doldurma alanına aktarıldı.");
    });
    row.querySelectorAll(".followup-chip").forEach((chip) => chip.addEventListener("click", () => sendChatMessage(chip.textContent)));

    container.appendChild(row);
    container.scrollTop = container.scrollHeight;
  }

  function resetChat() {
    state.chatHistory = []; state.activeSessionId = null;
    const container = document.getElementById("chatMessages");
    const welcome = document.getElementById("chatWelcome");
    container.querySelectorAll(".msg-row").forEach((el) => el.remove());
    if (welcome) welcome.style.display = "block";
    renderSessionDropdown();
  }

  // =========================================================================
  // Local Image Redaction Canvas
  // =========================================================================
  const redactState = { img: null, boxes: [], drawing: false, startX: 0, startY: 0, mime: "image/png" };

  function openRedactModalFromDataUrl(dataUrl, mimeType) {
    const img = new Image();
    img.onload = () => {
      redactState.img = img; redactState.boxes = []; redactState.mime = mimeType || "image/png";
      const canvas = document.getElementById("redactCanvas");
      const scale = img.width > 680 ? 680 / img.width : 1;
      canvas.width = Math.round(img.width * scale); canvas.height = Math.round(img.height * scale);
      redrawRedactCanvas();
      document.getElementById("redactModalBackdrop").classList.add("open");
    };
    img.src = dataUrl;
  }

  function redrawRedactCanvas(previewBox = null) {
    const canvas = document.getElementById("redactCanvas");
    const ctx = canvas.getContext("2d");
    if (!redactState.img) return;
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    ctx.drawImage(redactState.img, 0, 0, canvas.width, canvas.height);
    ctx.fillStyle = "#02141C";
    for (const b of redactState.boxes) ctx.fillRect(b.x, b.y, b.w, b.h);
    if (previewBox) { ctx.fillStyle = "rgba(245, 51, 63, 0.45)"; ctx.fillRect(previewBox.x, previewBox.y, previewBox.w, previewBox.h); }
  }

  function setAttachedImage(dataUrl, mimeType, redactedCount) {
    state.attachedImage = { dataUrl, mimeType };
    document.getElementById("attachedImgThumb").src = dataUrl;
    document.getElementById("attachedImgNote").textContent = redactedCount > 0
      ? `${redactedCount} alan siyah bantla kapatıldı · Gönderime hazır` : "Görsel eklendi · Sorunuzu yazıp Gönder'e basın";
    document.getElementById("attachedImgBar").style.display = "flex";
  }

  function clearAttachedImage() {
    state.attachedImage = null;
    document.getElementById("attachedImgBar").style.display = "none";
    document.getElementById("attachImgInput").value = "";
  }

  function readBlobAsDataUrl(blob) {
    return new Promise((res, rej) => { const r = new FileReader(); r.onload = () => res(r.result); r.onerror = rej; r.readAsDataURL(blob); });
  }

  // =========================================================================
  // FULL @fsm.edu.tr MAIL CLIENT (Real-Time IMAP IDLE + Folders + Attachments + HTML)
  // =========================================================================
  function handleMailLiveDelta(msg) {
    state.mailLiveConnected = true;
    const cfg = state.bootstrap?.settings || {};
    const mailPill = document.getElementById("mailConnStatusPill");
    if (mailPill && cfg.mailAddress) {
      mailPill.textContent = `🟢 ${cfg.mailAddress} · Canlı Dinleniyor`;
      mailPill.classList.add("connected");
    }

    const badge = document.getElementById("navMailBadge");
    if (badge) {
      if ((msg.unreadCount || 0) > 0) {
        badge.textContent = msg.unreadCount;
        badge.style.display = "inline-block";
      } else if (state.emails.length > 0) {
        badge.style.display = "none";
      }
    }

    const incoming = msg.newMessages || [];
    if (incoming.length === 0) return;

    if (state.mailFolder === "inbox") {
      if (state.emails.length === 0) {
        state.emails = incoming;
        state.lastMailFetchAt = Date.now();
        renderEmailList();
      } else {
        const existingUids = new Set(state.emails.map((x) => x.uid));
        const trulyNew = incoming.filter((m) => !existingUids.has(m.uid));
        if (trulyNew.length > 0) {
          state.emails = [...trulyNew, ...state.emails].slice(0, 60);
          state.lastMailFetchAt = Date.now();
          renderEmailList(); // Preserves state.selectedEmail & open draft intact!
        }
      }
    }

    if (!msg.isInitial && incoming.length > 0) {
      const latest = incoming[0];
      showToast(`📩 Yeni E-Posta: ${latest.fromName} — ${latest.subject}`);
    }
  }

  async function fetchCurrentMailFolder(opts = {}) {
    const silent = !!opts.silent;
    if (!silent) showToast("E-postalar yükleniyor...");
    const res = await callHost("fetchInbox", { folderKey: state.mailFolder, limit: 35 });
    if (res.ok) {
      state.emails = res.messages || [];
      state.lastMailFetchAt = Date.now();
      if (!silent) state.mailCategory = "Tümü";
      renderEmailList();
      if (!silent) showToast(res.message);
    } else if (!silent) {
      document.getElementById("mailSetupDrawer").style.display = "block";
      showToast(res.message || "İletiler alınamadı.");
    }
  }

  function renderEmailCategoryBar() {
    const bar = document.getElementById("mailCategoryBar");
    const counts = { "Tümü": state.emails.length };
    for (const m of state.emails) counts[m.category] = (counts[m.category] || 0) + 1;
    bar.innerHTML = Object.keys(counts).map((c) =>
      `<button type="button" class="cat-pill ${c === state.mailCategory ? "active" : ""}" data-mcat="${escHtml(c)}">${escHtml(c)} (${counts[c]})</button>`).join("");
    bar.querySelectorAll(".cat-pill").forEach((b) =>
      b.addEventListener("click", () => { state.mailCategory = b.dataset.mcat; renderEmailList(); }));
  }

  function renderEmailList() {
    renderEmailCategoryBar();
    const pane = document.getElementById("mailListPane");
    const q = normTR(document.getElementById("mailSearchInput").value.trim());
    const filtered = state.emails.filter((m) => {
      if (state.mailCategory !== "Tümü" && m.category !== state.mailCategory) return false;
      if (!q) return true;
      return normTR(`${m.fromName} ${m.fromAddress} ${m.subject} ${m.preview} ${(m.attachments || []).map((a) => a.fileName).join(" ")}`).includes(q);
    });

    const badge = document.getElementById("navMailBadge");
    if (state.mailFolder === "inbox" && state.emails.length > 0) {
      const unread = state.emails.filter((m) => m.isUnread).length;
      badge.textContent = unread > 0 ? unread : state.emails.length;
      badge.style.display = "inline-block";
    }

    if (filtered.length === 0) {
      pane.innerHTML = `<div class="empty-state-box"><div class="empty-ico">📭</div><h3>İleti Bulunamadı</h3><p>Klasörü yenileyin veya aramayı temizleyin.</p></div>`;
      return;
    }

    pane.innerHTML = filtered.map((m) => {
      const attCount = (m.attachments || []).length;
      return `<div class="mail-item ${state.selectedEmail?.uid === m.uid ? "active" : ""}" data-uid="${escHtml(m.uid)}">
        <div class="mail-item-top">
          <span class="mail-sender">${m.isUnread ? "● " : ""}${escHtml(m.fromName)}</span>
          <span class="mail-date">${attCount > 0 ? `📎${attCount} · ` : ""}${escHtml(m.dateDisplay)}</span>
        </div>
        <div class="mail-subj">${escHtml(m.subject)}</div>
        <div class="mail-prev">${escHtml(m.preview)}</div>
        <span class="mail-cat-chip">${escHtml(m.category)}</span>
      </div>`;
    }).join("");

    pane.querySelectorAll(".mail-item").forEach((el) =>
      el.addEventListener("click", () => {
        state.selectedEmail = state.emails.find((x) => x.uid === el.dataset.uid) || null;
        renderEmailList();
        renderSelectedEmailDetail();
      }));
  }

  function renderSelectedEmailDetail() {
    const pane = document.getElementById("mailDetailPane");
    const m = state.selectedEmail;
    if (!m) return;

    const atts = m.attachments || [];
    const attHtml = atts.length > 0
      ? `<div class="att-box">
           <div class="att-box-title">📎 Ekli Dosyalar (${atts.length}) — Açmak veya İndirmek İçin Tıklayın</div>
           <div class="att-chips-row">
             ${atts.map((a) => `
               <div class="att-chip">
                 <span class="att-ext ${escHtml((a.extension || "").toLowerCase())}">${escHtml(a.extension || "DOSYA")}</span>
                 <span>${escHtml(a.fileName)} <small style="color:#64748B;">${formatSize(a.sizeBytes)}</small></span>
                 <button type="button" class="btn btn-teal btn-icon-sm att-open-btn" data-idx="${a.index}">Aç</button>
                 <button type="button" class="btn btn-outline btn-icon-sm att-save-btn" data-idx="${a.index}" data-name="${escHtml(a.fileName)}">Kaydet</button>
               </div>`).join("")}
           </div>
         </div>` : "";

    const bodyHtml = m.htmlBody
      ? `<iframe id="mailHtmlPreviewFrame" class="mail-html-frame" sandbox="allow-same-origin"></iframe>`
      : `<div style="background:#F8FAFC;border:1px solid #E2E8F0;border-radius:12px;padding:14px;white-space:pre-wrap;font-size:13.5px;max-height:320px;overflow-y:auto;">${escHtml(m.bodyText)}</div>`;

    pane.innerHTML = `
      <div class="card-box">
        <div class="doc-card-top" style="margin-bottom:8px;">
          <span class="doc-cat-tag">${escHtml(m.category)}</span>
          <div class="btn-group-wrap">
            <span class="doc-meta-line">${escHtml(m.dateDisplay)}</span>
            <button type="button" class="btn btn-outline btn-icon-sm" id="mailToggleReadBtn">${m.isUnread ? "Okundu İşaretle" : "Okunmadı İşaretle"}</button>
          </div>
        </div>
        <h3 style="margin:0 0 6px;font-size:17.5px;color:#02141C;">${escHtml(m.subject)}</h3>
        <div class="doc-meta-line" style="margin-bottom:10px;">
          <strong>Gönderen:</strong> ${escHtml(m.fromName)} &lt;${escHtml(m.fromAddress)}&gt;
          ${m.toDisplay ? ` · <strong>Alıcı:</strong> ${escHtml(m.toDisplay)}` : ""}
        </div>
        ${attHtml}
        ${bodyHtml}
        <div class="btn-group-wrap" style="margin-top:13px;">
          <button type="button" class="btn btn-red" id="mailAiAnalyzeBtn">🤖 ${atts.length > 0 ? "Eklerle Birlikte İncele &amp; Yanıt Üret" : "KVKK Gizle, İncele &amp; Yanıt Üret"}</button>
          <button type="button" class="btn btn-teal-soft" id="mailDirectReplyBtn">↩️ Yanıtla</button>
          <button type="button" class="btn btn-outline" id="mailForwardBtn">↪️ İlet</button>
          <button type="button" class="btn btn-outline" id="mailAskInChatBtn">💬 Sohbette İncele</button>
        </div>
      </div>
      <div id="mailInlineDraftBox" style="margin-top:14px;"></div>`;

    // Render sanitized HTML mail safely inside iframe with no-referrer & smooth auto-height
    const frame = pane.querySelector("#mailHtmlPreviewFrame");
    if (frame && m.htmlBody) {
      frame.onload = () => {
        try {
          const doc = frame.contentDocument || frame.contentWindow?.document;
          if (doc?.body) {
            const h = Math.min(580, Math.max(220, doc.body.scrollHeight + 32));
            frame.style.height = `${h}px`;
          }
        } catch { }
      };
      frame.srcdoc = `<!DOCTYPE html><html><head><meta charset="utf-8"><meta name="referrer" content="no-referrer"><style>body{font-family:'Segoe UI',Arial,sans-serif;font-size:13.5px;color:#1E293B;margin:12px;line-height:1.55;word-wrap:break-word;}img{max-width:100%;height:auto;}table{max-width:100%;border-collapse:collapse;}</style></head><body>${m.htmlBody}</body></html>`;
    }

    // Wire attachment Open & Save buttons (PDF, Excel, Word, Images!)
    pane.querySelectorAll(".att-open-btn").forEach((b) => b.addEventListener("click", async () => {
      showToast("Ek dosya indiriliyor ve açılıyor...");
      const r = await callHost("openMailAttachment", { folderKey: m.folderKey, uid: m.uid, index: Number(b.dataset.idx) });
      showToast(r.message || (r.ok ? "Açıldı." : "Açılamadı."));
    }));
    pane.querySelectorAll(".att-save-btn").forEach((b) => b.addEventListener("click", async () => {
      const r = await callHost("saveMailAttachment", { folderKey: m.folderKey, uid: m.uid, index: Number(b.dataset.idx), fileName: b.dataset.name });
      if (!r.cancelled) showToast(r.message || "Kaydedildi.");
    }));

    pane.querySelector("#mailToggleReadBtn").addEventListener("click", async () => {
      const target = m.isUnread;
      const r = await callHost("setMailReadFlag", { folderKey: m.folderKey, uid: m.uid, markAsRead: target });
      if (r.ok) { m.isUnread = !target; renderEmailList(); renderSelectedEmailDetail(); }
      showToast(r.message);
    });

    pane.querySelector("#mailAiAnalyzeBtn").addEventListener("click", () => generateInlineDraftForEmail(m));
    pane.querySelector("#mailDirectReplyBtn").addEventListener("click", () => {
      openEmailComposerModal({
        heading: "E-Postayı Yanıtla", to: m.fromAddress,
        subject: m.subject.startsWith("Ynt:") || m.subject.startsWith("Re:") ? m.subject : `Ynt: ${m.subject}`,
        incomingMessage: m.bodyText, senderName: m.fromName, inReplyTo: m.messageId, initialBody: "", autoGenerate: false
      });
    });
    pane.querySelector("#mailForwardBtn").addEventListener("click", () => {
      openEmailComposerModal({
        heading: "E-Postayı İlet", to: "",
        subject: `İlt: ${m.subject}`,
        incomingMessage: m.bodyText, senderName: "", initialBody: `\n\n--- İletilen İleti ---\nGönderen: ${m.fromName} <${m.fromAddress}>\nTarih: ${m.dateDisplay}\nKonu: ${m.subject}\n\n${m.bodyText}`, autoGenerate: false
      });
    });
    pane.querySelector("#mailAskInChatBtn").addEventListener("click", () => {
      const { masked } = maskPersonalData(`${m.subject}\n\n${m.bodyText}`, "labeled");
      switchTab("asistan");
      sendChatMessage(`Aşağıdaki gelen e-postayı inceleyip nasıl cevap vermemiz gerektiğini özetle:\n\n${masked}`);
    });
  }

  async function generateInlineDraftForEmail(m) {
    const box = document.getElementById("mailInlineDraftBox");
    state.inlineOutboundAttachments = [];
    const hasAtts = (m.attachments || []).length > 0;
    box.innerHTML = `<div class="card-box"><div class="typing-dots"><span></span><span></span><span></span></div> <span style="font-size:12.5px;color:#64748B;">${hasAtts ? "Ekli Excel/PDF/Word dosyaları okunuyor, KVKK gizleniyor ve yanıt taslağı üretiliyor..." : "Kişisel veriler gizleniyor, mevzuat + duyurular taranıp yanıt taslağı hazırlanıyor..."}</span></div>`;

    const { masked } = maskPersonalData(m.bodyText, "labeled");
    if (m.fromName) state.kvkkVault["[AD_SOYAD]"] = m.fromName;
    if (m.fromAddress) state.kvkkVault["[EPOSTA]"] = m.fromAddress;

    // Smart tone default: @fsm.edu.tr colleague -> kurum_ici, student/external -> ogrenci
    const defaultTone = (m.fromAddress || "").toLowerCase().endsWith("@fsm.edu.tr") && !(m.fromAddress || "").toLowerCase().includes("@stu.")
      ? "kurum_ici" : "ogrenci";

    try {
      const draft = await callHost("draftEmail", {
        subject: m.subject, message: masked, senderName: "[AD_SOYAD]",
        tone: defaultTone, existingAnswer: "",
        folderKey: m.folderKey || "inbox", uid: m.uid || ""
      });
      if (draft.quota) renderQuotaStrip(draft.quota, state.bootstrap?.settings);
      const restoredBody = restoreFromVault(draft.body || "");

      box.innerHTML = `
        <div class="card-box">
          <div class="card-box-head-flex" style="margin-bottom:10px;">
            <h3 class="card-box-title" style="margin:0;">✉️ Hazır Yanıt Taslağı (Onayınız Olmadan Gönderilmez)</h3>
            <span class="mode-badge">${escHtml(draft.modeLabel || "")}</span>
          </div>
          <div class="email-modal-grid">
            <div class="form-row"><label class="form-label">Alıcı</label><input type="email" id="inlineReplyTo" class="input-field" value="${escHtml(m.fromAddress)}" /></div>
            <div class="form-row"><label class="form-label">Kullanılacak İmza</label><select id="inlineSigSelect" class="input-field"></select></div>
          </div>
          <div class="form-row"><label class="form-label">Konu</label><input type="text" id="inlineReplySubj" class="input-field" value="${escHtml(draft.subject)}" /></div>
          <div class="form-row"><label class="form-label">Yanıt Metni (İmzanız gönderim sırasında otomatik eklenir)</label><textarea id="inlineReplyBody" class="kvkk-textarea" style="min-height:200px;">${escHtml(restoredBody)}</textarea></div>
          <div class="form-row">
            <div class="btn-group-wrap">
              <button type="button" class="btn btn-outline btn-sm" id="inlineAddAttBtn">📎 Dosya Ekle</button>
              <div id="inlineAttChips" class="att-chips-row"></div>
            </div>
          </div>
          <div class="btn-group-wrap">
            <button type="button" class="btn btn-red" id="inlineSendApproveBtn">✅ İnceledim, Onaylıyorum — Gönder</button>
            <button type="button" class="btn btn-outline" id="inlineCopyDraftBtn">📋 Kopyala</button>
          </div>
        </div>`;

      populateSignatureDropdown(box.querySelector("#inlineSigSelect"));

      box.querySelector("#inlineAddAttBtn").addEventListener("click", async () => {
        const r = await callHost("pickOutboundAttachments");
        if (!r.cancelled && r.files) {
          state.inlineOutboundAttachments.push(...r.files);
          renderOutboundAttChips(box.querySelector("#inlineAttChips"), state.inlineOutboundAttachments);
        }
      });

      box.querySelector("#inlineCopyDraftBtn").addEventListener("click", async () => {
        await callHost("copyText", { text: box.querySelector("#inlineReplyBody").value });
        showToast("Taslak panoya kopyalandı.");
      });

      box.querySelector("#inlineSendApproveBtn").addEventListener("click", async () => {
        const to = box.querySelector("#inlineReplyTo").value.trim();
        const subj = box.querySelector("#inlineReplySubj").value.trim();
        const body = box.querySelector("#inlineReplyBody").value;
        const sigId = box.querySelector("#inlineSigSelect").value;
        if (!window.confirm(`Bu e-postayı gerçekten göndermek istiyor musunuz?\n\nAlıcı: ${to}\nKonu: ${subj}`)) return;
        showToast("E-posta gönderiliyor...");
        const res = await callHost("sendApprovedEmail", {
          to, cc: "", subject: subj, body, signatureId: sigId,
          attachments: state.inlineOutboundAttachments.map((f) => f.path),
          inReplyTo: m.messageId
        });
        showToast(res.message || (res.ok ? "Gönderildi." : "Gönderilemedi."));
      });
    } catch (err) {
      box.innerHTML = `<div class="card-box" style="color:#B91C1C;">Taslak üretilemedi: ${escHtml(err.message)}</div>`;
    }
  }

  function renderOutboundAttChips(container, arr) {
    if (!container) return;
    container.innerHTML = arr.map((f, idx) =>
      `<span class="att-chip"><span>${escHtml(f.name)}</span> <button type="button" class="link-btn rem-att" data-idx="${idx}">✕</button></span>`).join("");
    container.querySelectorAll(".rem-att").forEach((b) =>
      b.addEventListener("click", () => { arr.splice(Number(b.dataset.idx), 1); renderOutboundAttChips(container, arr); }));
  }

  async function openEmailComposerModal(ctx) {
    state.emailModalContext = ctx;
    state.outboundAttachments = [];
    document.getElementById("emailModalHeading").textContent = ctx.heading || "E-Posta Hazırla & Onayla";
    document.getElementById("emToInput").value = ctx.to || "";
    document.getElementById("emCcInput").value = "";
    document.getElementById("emSubjectInput").value = ctx.subject || "";
    document.getElementById("emBodyInput").value = ctx.initialBody || "";
    document.getElementById("emFillName").value = ctx.senderName || state.kvkkVault["[AD_SOYAD]"] || "";
    document.getElementById("emFillNo").value = state.kvkkVault["[OGRENCI_NO]"] || "";
    populateSignatureDropdown(document.getElementById("emSignatureSelect"));
    renderOutboundAttChips(document.getElementById("emOutboundAttList"), state.outboundAttachments);
    document.getElementById("emailModalBackdrop").classList.add("open");
    if (ctx.autoGenerate) await regenerateEmailModalDraft();
  }

  async function regenerateEmailModalDraft() {
    const ctx = state.emailModalContext || {};
    const tone = document.getElementById("emToneSelect").value;
    document.getElementById("emBodyInput").value = "E-posta taslağı hazırlanıyor...";
    try {
      const draft = await callHost("draftEmail", {
        subject: document.getElementById("emSubjectInput").value || ctx.subject || "",
        message: ctx.incomingMessage || document.getElementById("emSubjectInput").value || "",
        senderName: "[AD_SOYAD]", tone, existingAnswer: ctx.existingAnswer || ""
      });
      if (draft.quota) renderQuotaStrip(draft.quota, state.bootstrap?.settings);
      if (draft.subject) document.getElementById("emSubjectInput").value = draft.subject;
      document.getElementById("emBodyInput").value = restoreFromVault(draft.body || "");
    } catch (err) {
      document.getElementById("emBodyInput").value = `Taslak hazırlanamadı: ${err.message}`;
    }
  }

  // =========================================================================
  // Announcements (Deduplicated!), Library, Calendar, KVKK
  // =========================================================================
  function renderRailLatestAnnouncements() {
    const anns = (state.bootstrap?.announcements || []).slice(0, 3);
    const list = document.getElementById("railLatestAnns");
    list.innerHTML = anns.length === 0
      ? `<div class="rail-date-item">Duyurular senkronize ediliyor...</div>`
      : anns.map((a) => `<div class="rail-date-item" data-ann-id="${escHtml(a.id)}"><div class="rail-date-when">${escHtml(a.dateDisplay)} · ${escHtml(a.sourceBoard)}</div><div class="rail-date-title">${escHtml(a.title)}</div></div>`).join("");
    list.querySelectorAll(".rail-date-item").forEach((el) => el.addEventListener("click", () => openAnnouncementDrawer(el.dataset.annId)));
  }

  function renderAnnouncements() {
    const anns = state.bootstrap?.announcements || [];
    const lastSync = state.bootstrap?.announcementsLastSync || "";
    if (lastSync) document.getElementById("annSyncMeta").textContent = `Son tarama: ${lastSync} · ${anns.length} tekil güncel resmî duyuru & Resmî Gazete kaydı (30 dk'da bir otomatik yenilenir).`;

    const preferredOrder = ["Tümü", "Öğrenci İşleri", "FSMVÜ Genel", "YÖK", "Resmî Gazete"];
    const present = new Set(anns.map((a) => a.sourceBoard));
    const boards = preferredOrder.filter((b) => b === "Tümü" || present.has(b));
    const pills = document.getElementById("annBoardPills");
    pills.innerHTML = boards.map((b) => `<button type="button" class="cat-pill ${b === state.annBoard ? "active" : ""}" data-board="${escHtml(b)}">${escHtml(b)}</button>`).join("");
    pills.querySelectorAll(".cat-pill").forEach((p) => p.addEventListener("click", () => { state.annBoard = p.dataset.board; renderAnnouncements(); }));

    const q = normTR(document.getElementById("annSearchInput").value.trim());
    const filtered = anns.filter((a) => {
      if (state.annBoard !== "Tümü" && a.sourceBoard !== state.annBoard) return false;
      if (!q) return true;
      return normTR(`${a.title} ${a.summary} ${a.category} ${a.dateDisplay}`).includes(q);
    });

    const boardTagCls = (b) => b === "YÖK" ? "yok" : (b === "Resmî Gazete" ? "rg" : "");
    const grid = document.getElementById("annGrid");
    grid.innerHTML = filtered.length === 0
      ? `<div class="card-box">Eşleşen duyuru bulunamadı.</div>`
      : filtered.map((a) => `
          <article class="ann-card">
            <div class="ann-top"><span class="doc-cat-tag ${boardTagCls(a.sourceBoard)}">${escHtml(a.sourceBoard)}</span><span class="ann-date-badge">${escHtml(a.dateDisplay)}</span></div>
            <h3 style="margin:0;font-size:15px;color:#02141C;">${escHtml(a.title)}</h3>
            <p class="doc-summary">${escHtml(a.summary)}</p>
            <div class="doc-actions">
              <button type="button" class="btn btn-teal btn-sm ann-read-btn" data-id="${escHtml(a.id)}">Duyuruyu Oku</button>
              <button type="button" class="btn btn-teal-soft btn-sm ann-ask-btn" data-title="${escHtml(a.title)}">Asistana Sor</button>
              <button type="button" class="btn btn-outline btn-icon-sm ann-url-btn" data-url="${escHtml(a.url)}" title="Resmî sayfada aç">↗</button>
            </div>
          </article>`).join("");

    grid.querySelectorAll(".ann-read-btn").forEach((b) => b.addEventListener("click", () => openAnnouncementDrawer(b.dataset.id)));
    grid.querySelectorAll(".ann-ask-btn").forEach((b) => b.addEventListener("click", () => { switchTab("asistan"); sendChatMessage(`"${b.dataset.title}" duyurusundaki önemli detaylar nelerdir?`); }));
    grid.querySelectorAll(".ann-url-btn").forEach((b) => b.addEventListener("click", () => callHost("openUrl", { url: b.dataset.url })));
  }

  function openAnnouncementDrawer(annId) {
    const a = (state.bootstrap?.announcements || []).find((x) => x.id === annId);
    if (!a) return;
    state.activeDrawerDoc = { id: a.id, sourceUrl: a.url, isAnnouncement: true };
    document.getElementById("drawerCategory").textContent = `${a.sourceBoard} · ${a.dateDisplay}`;
    document.getElementById("drawerTitle").textContent = a.title;
    document.getElementById("drawerOpenExternalBtn").style.display = "none";
    document.getElementById("drawerOpenUrlBtn").style.display = a.url ? "inline-flex" : "none";
    document.getElementById("drawerPdfFrame").style.display = "none";

    const richBox = document.getElementById("drawerRichHtml");
    const textBox = document.getElementById("drawerTextContent");
    if (a.htmlContent && a.htmlContent.trim()) {
      textBox.style.display = "none";
      richBox.style.display = "block";
      richBox.innerHTML = a.htmlContent;
      richBox.querySelectorAll("a[href]").forEach((lnk) => {
        lnk.addEventListener("click", (ev) => {
          ev.preventDefault();
          const href = lnk.getAttribute("href");
          if (href) callHost("openUrl", { url: href });
        });
      });
    } else {
      richBox.style.display = "none";
      textBox.style.display = "block";
      textBox.textContent = a.content || a.summary || a.title;
    }
    document.getElementById("docDrawerBackdrop").classList.add("open");
  }

  async function openDocumentDrawer(docId, page = 1) {
    const ann = (state.bootstrap?.announcements || []).find((x) => x.id === docId);
    if (ann) { openAnnouncementDrawer(docId); return; }
    const doc = (state.bootstrap?.documents || []).find((d) => d.id === docId);
    if (!doc) { showToast("Belge bulunamadı."); return; }

    state.activeDrawerDoc = doc;
    document.getElementById("drawerCategory").textContent = `${doc.category} · ${doc.fileType}`;
    document.getElementById("drawerTitle").textContent = doc.title;
    document.getElementById("drawerOpenExternalBtn").style.display = "inline-flex";
    document.getElementById("drawerOpenUrlBtn").style.display = doc.sourceUrl ? "inline-flex" : "none";

    const pdfFrame = document.getElementById("drawerPdfFrame");
    const richBox = document.getElementById("drawerRichHtml");
    const textBox = document.getElementById("drawerTextContent");
    richBox.style.display = "none";
    if (doc.fileType === "PDF") {
      const host = doc.isUserAdded ? "kullanici.fsmvu.local" : "kaynaklar.fsmvu.local";
      pdfFrame.src = `https://${host}/${doc.relativePath.split("/").map(encodeURIComponent).join("/")}#page=${page}`;
      pdfFrame.style.display = "block"; textBox.style.display = "none";
    } else {
      pdfFrame.style.display = "none"; pdfFrame.src = "about:blank";
      textBox.style.display = "block"; textBox.textContent = "Yükleniyor...";
      const res = await callHost("readDocument", { docId });
      textBox.textContent = res.content || "İçerik boş.";
    }
    document.getElementById("docDrawerBackdrop").classList.add("open");
  }

  function closeDocumentDrawer() {
    document.getElementById("docDrawerBackdrop").classList.remove("open");
    document.getElementById("drawerPdfFrame").src = "about:blank";
  }

  function renderLibrary() {
    const docs = state.bootstrap?.documents || [];
    const cats = ["Tümü", ...Array.from(new Set(docs.map((d) => d.category)))];
    const pills = document.getElementById("libCategoryPills");
    pills.innerHTML = cats.map((c) => `<button type="button" class="cat-pill ${c === state.libCategory ? "active" : ""}" data-cat="${escHtml(c)}">${escHtml(c)}</button>`).join("");
    pills.querySelectorAll(".cat-pill").forEach((p) => p.addEventListener("click", () => { state.libCategory = p.dataset.cat; renderLibrary(); }));

    const q = normTR(document.getElementById("libSearchInput").value.trim());
    const filtered = docs.filter((d) => (state.libCategory === "Tümü" || d.category === state.libCategory) && (!q || normTR(`${d.title} ${d.category} ${d.summary}`).includes(q)));
    const catTagCls = (d) => d.isUserAdded ? "user" : (d.category.includes("Kanun") ? "law" : (d.category.includes("YÖK") ? "yok" : ""));
    const grid = document.getElementById("libraryDocGrid");
    grid.innerHTML = filtered.length === 0 ? `<div class="card-box">Eşleşen belge bulunamadı.</div>` : filtered.map((d) => `
      <article class="doc-card">
        <div class="doc-card-top"><span class="doc-cat-tag ${catTagCls(d)}">${escHtml(d.category)}</span><span class="doc-type-tag">${escHtml(d.fileType)}</span></div>
        <h3>${escHtml(d.title)}</h3>
        <p class="doc-summary">${escHtml(d.summary)}</p>
        <div class="doc-meta-line">${d.pageCount || 1} sayfa · ${Math.max(1, Math.round((d.sizeBytes || 0) / 1024))} KB</div>
        <div class="doc-actions">
          <button type="button" class="btn btn-teal btn-sm btn-preview" data-id="${escHtml(d.id)}" style="flex:1;">Belgeyi Aç</button>
          <button type="button" class="btn btn-outline btn-icon-sm btn-ext" data-id="${escHtml(d.id)}" title="Varsayılan uygulamada aç">📁</button>
          ${d.sourceUrl ? `<button type="button" class="btn btn-outline btn-icon-sm btn-url" data-url="${escHtml(d.sourceUrl)}" title="Resmî sayfa">↗</button>` : ""}
        </div>
      </article>`).join("");

    grid.querySelectorAll(".btn-preview").forEach((b) => b.addEventListener("click", () => openDocumentDrawer(b.dataset.id, 1)));
    grid.querySelectorAll(".btn-ext").forEach((b) => b.addEventListener("click", () => callHost("openDocumentExternal", { docId: b.dataset.id })));
    grid.querySelectorAll(".btn-url").forEach((b) => b.addEventListener("click", () => callHost("openUrl", { url: b.dataset.url })));
  }

  async function runFullTextLibrarySearch(query) {
    const box = document.getElementById("libLiveSearchBanner");
    const q = (query || "").trim();
    if (q.length < 2) { box.style.display = "none"; return; }
    try {
      const hits = await callHost("search", { query: q });
      if (!hits || hits.length === 0) { box.style.display = "none"; return; }
      box.style.display = "block";
      box.innerHTML = `<div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:9px;"><strong style="color:#004E63;">Tam Metin Eşleşmeleri (${hits.length})</strong><button type="button" class="link-btn" id="askSearchedInChatBtn">Yapay Zekâya Sor →</button></div>
        <div style="display:flex;flex-direction:column;gap:7px;">${hits.slice(0, 7).map((h) => `<div style="padding:8px 10px;background:#F8FAFC;border:1px solid #E2E8F0;border-radius:9px;display:flex;justify-content:space-between;align-items:center;gap:10px;"><div><div style="font-size:11px;font-weight:700;color:#006580;">${escHtml(h.category)} · ${escHtml(h.fileType)}${h.fileType === "PDF" ? ` · s.${h.page}` : ""}</div><div style="font-weight:700;color:#02141C;">${escHtml(h.title)}</div><div style="font-size:12px;color:#475569;">${escHtml(h.snippet)}</div></div>${h.kind === "document" ? `<button type="button" class="btn btn-teal-soft btn-sm hit-open-btn" data-id="${escHtml(h.docId)}" data-page="${h.page || 1}">Aç</button>` : ""}</div>`).join("")}</div>`;
      box.querySelector("#askSearchedInChatBtn").addEventListener("click", () => { switchTab("asistan"); sendChatMessage(q); });
      box.querySelectorAll(".hit-open-btn").forEach((b) => b.addEventListener("click", () => openDocumentDrawer(b.dataset.id, Number(b.dataset.page || 1))));
    } catch { }
  }

  function getTodayIso() { const n = new Date(); return `${n.getFullYear()}-${String(n.getMonth() + 1).padStart(2, "0")}-${String(n.getDate()).padStart(2, "0")}`; }
  function daysBetween(isoA, isoB) { return Math.round((new Date(isoB + "T00:00:00") - new Date(isoA + "T00:00:00")) / 86400000); }

  function renderRailUpcomingDates() {
    const events = state.bootstrap?.calendar?.events || [];
    const today = getTodayIso();
    const upcoming = events.filter((e) => (e.end_date || e.start_date) >= today).sort((a, b) => (a.start_date || "").localeCompare(b.start_date || "")).slice(0, 4);
    const list = document.getElementById("railUpcomingDates");
    list.innerHTML = upcoming.length === 0 ? `<div class="rail-date-item">2026–2027 takvimi tamamlandı.</div>`
      : upcoming.map((ev) => `<div class="rail-date-item" data-goto-cal="1"><div class="rail-date-when">${escHtml(ev.display_date)}</div><div class="rail-date-title">${escHtml(ev.title)}</div><div class="rail-date-rem">${daysBetween(today, ev.start_date) > 0 ? `${daysBetween(today, ev.start_date)} gün kaldı` : "Şu an devam ediyor"}</div></div>`).join("");
    list.querySelectorAll("[data-goto-cal]").forEach((el) => el.addEventListener("click", () => switchTab("takvim")));
  }

  function renderCalendar() {
    const cal = state.bootstrap?.calendar || { events: [] };
    const today = getTodayIso();
    document.getElementById("calMetaLine").textContent = `Senato Kararı: ${cal.senate_decision || "30/07/2026-243/01"} · ${(cal.events || []).length} resmî kayıt`;
    const periods = ["Tümü", ...Array.from(new Set((cal.events || []).map((e) => e.period)))];
    const pills = document.getElementById("calPeriodPills");
    pills.innerHTML = periods.map((p) => `<button type="button" class="cat-pill ${normTR(p) === normTR(state.calPeriod) ? "active" : ""}" data-period="${escHtml(p)}">${escHtml(p)}</button>`).join("");
    pills.querySelectorAll(".cat-pill").forEach((b) => b.addEventListener("click", () => { state.calPeriod = b.dataset.period; renderCalendar(); }));

    const q = normTR(document.getElementById("calSearchInput").value.trim());
    const filtered = (cal.events || []).filter((e) => {
      if (state.calPeriod !== "Tümü" && normTR(e.period) !== normTR(state.calPeriod)) return false;
      if (!state.calShowPast && !q && (e.end_date || e.start_date) < today) return false;
      return !q || normTR(`${e.title} ${e.display_date} ${e.period}`).includes(q);
    });

    const tbody = document.getElementById("calTableBody");
    tbody.innerHTML = filtered.length === 0
      ? `<tr><td colspan="5" style="text-align:center;color:#64748B;padding:20px;">Eşleşen yaklaşan etkinlik yok.</td></tr>`
      : filtered.map((ev) => {
          const ds = daysBetween(today, ev.start_date), de = daysBetween(today, ev.end_date || ev.start_date);
          const st = ds > 0 ? `<span class="cal-status-pill future">${ds} gün kaldı</span>` : (de >= 0 ? `<span class="cal-status-pill active">Devam Ediyor</span>` : `<span class="cal-status-pill past">Tamamlandı</span>`);
          return `<tr class="${ev.is_critical ? "critical" : ""}"><td><strong>${escHtml(ev.display_date)}</strong></td><td>${escHtml(ev.title)}</td><td>${escHtml(ev.period)}</td><td>${st}</td><td><button type="button" class="btn btn-teal-soft btn-sm btn-ics-one" data-ev-id="${escHtml(ev.id)}">.ics Kaydet</button></td></tr>`;
        }).join("");
    tbody.querySelectorAll(".btn-ics-one").forEach((b) => b.addEventListener("click", () => {
      const ev = (cal.events || []).find((x) => x.id === b.dataset.evId); if (ev) exportIcs([ev], `FSMVU_${ev.id}.ics`);
    }));
  }

  function buildIcsString(events) {
    const fmt = (iso, add1) => { const d = new Date(iso + "T00:00:00"); if (add1) d.setDate(d.getDate() + 1); return `${d.getFullYear()}${String(d.getMonth() + 1).padStart(2, "0")}${String(d.getDate()).padStart(2, "0")}`; };
    const esc = (s) => String(s || "").replace(/\\/g, "\\\\").replace(/;/g, "\\;").replace(/,/g, "\\,").replace(/\n/g, "\\n");
    const lines = ["BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//FSMVU Ogrenci Isleri//Mevzuat Asistani 1.0//TR", "CALSCALE:GREGORIAN", "X-WR-CALNAME:FSMVU 2026-2027 Akademik Takvim"];
    for (const ev of events) lines.push("BEGIN:VEVENT", `UID:${ev.id}@fsmvu.edu.tr`, `DTSTART;VALUE=DATE:${fmt(ev.start_date, false)}`, `DTEND;VALUE=DATE:${fmt(ev.end_date || ev.start_date, true)}`, `SUMMARY:${esc(ev.title)}`, `DESCRIPTION:${esc(ev.period)}`, "END:VEVENT");
    lines.push("END:VCALENDAR");
    return lines.join("\r\n");
  }

  async function exportIcs(events, fileName) {
    const res = await callHost("saveIcsFile", { content: buildIcsString(events), fileName });
    if (res && !res.cancelled && res.ok) showToast(`Takvim kaydedildi: ${fileName}`);
  }

  function renderUserDocsList() {
    const userDocs = (state.bootstrap?.documents || []).filter((d) => d.isUserAdded);
    document.getElementById("userDocsCount").textContent = userDocs.length;
    const list = document.getElementById("userDocsList");
    list.innerHTML = userDocs.length === 0 ? `<div class="field-hint">Henüz sonradan eklenmiş belge yok.</div>`
      : userDocs.map((d) => `<div class="user-doc-row"><div><div class="user-doc-title">${escHtml(d.title)}</div><div class="user-doc-meta">${escHtml(d.category)} · ${escHtml(d.fileType)} · ${d.pageCount} sayfa</div></div><div class="btn-group-wrap"><button type="button" class="btn btn-teal-soft btn-sm udoc-open" data-id="${escHtml(d.id)}">Aç</button><button type="button" class="btn btn-outline btn-sm udoc-del" data-id="${escHtml(d.id)}">Sil</button></div></div>`).join("");
    list.querySelectorAll(".udoc-open").forEach((b) => b.addEventListener("click", () => openDocumentDrawer(b.dataset.id, 1)));
    list.querySelectorAll(".udoc-del").forEach((b) => b.addEventListener("click", async () => {
      const res = await callHost("deleteUserDoc", { docId: b.dataset.id });
      if (res.ok && res.bootstrap) { applyBootstrap(res.bootstrap); showToast("Belge kaldırıldı."); }
    }));
  }

  function showImportFeedback(res) {
    const box = document.getElementById("srcImportFeedback");
    box.style.display = "block";
    const lines = [];
    if (res.importedCount > 0) lines.push(`✅ ${res.importedCount} belge tarandı ve ${res.totalChunksAdded} bölüm dizine eklendi.`);
    if (res.skippedCount > 0) lines.push(`⚠️ ${res.skippedCount} dosya atlandı.`);
    if (res.warnings?.length) lines.push(res.warnings.join(" | "));
    box.textContent = lines.join(" ");
  }

  // =========================================================================
  // 14-Category Local KVKK Masking & Restore Engine (100% On-Device RAM Vault)
  // =========================================================================
  const KVKK_INSTITUTIONAL_ALLOWLIST = [
    "fatih sultan", "sultan mehmet", "mehmet vakif", "vakif universite", "ogrenci isleri",
    "yuksekogretim kurulu", "resmi gazete", "egitim fakulte", "hukuk fakulte", "muhendislik fakulte",
    "meslek yuksekokul", "islami ilimler", "insan ve toplum", "iktisadi ve idari", "sanat tasarim",
    "guzel sanatlar", "genel sekreter", "insan kaynak", "bilgi islem", "guz yariyili",
    "bahar yariyili", "yaz okulu", "senato karar", "mutevelli heyet", "akademik takvim",
    "cift anadal", "yatay gecis", "dikey gecis", "kayit dondur", "butunleme sinav", "final sinav",
    "mazeret sinav", "burs yonerge", "turkce ogretmen", "arapca ogretmen", "bilgisayar muhendis",
    "yazilim muhendis", "hava lojist", "topkapi yerleske", "halic yerleske", "ustun basari",
    "turkiye cumhuriyet", "milli egitim", "goc idare", "askerlik sube", "sosyal guvenlik"
  ];

  function isInstitutionalPhrase(phrase) {
    const n = normTR(phrase);
    return KVKK_INSTITUTIONAL_ALLOWLIST.some((w) => n.includes(w));
  }

  function allocateKvkkTag(baseTag, rawVal, mode) {
    const cleanVal = String(rawVal || "").trim();
    if (!cleanVal) return rawVal;
    // Reuse existing tag if identical value already stored in vault
    for (const [k, v] of Object.entries(state.kvkkVault)) {
      if (v === cleanVal) return mode === "labeled" ? k : "XXXXX";
    }
    const baseName = baseTag.replace(/^\[|\]$/g, "");
    let tag = `[${baseName}]`;
    let idx = 2;
    while (state.kvkkVault[tag] && state.kvkkVault[tag] !== cleanVal) {
      tag = `[${baseName}_${idx++}]`;
    }
    state.kvkkVault[tag] = cleanVal;
    return mode === "labeled" ? tag : "XXXXX";
  }

  function maskPersonalData(text, mode = "labeled") {
    let out = String(text || "");
    const counts = {
      iban: 0, card: 0, email: 0, foreignId: 0, tc: 0, passport: 0,
      secret: 0, docBarcode: 0, health: 0, birthDate: 0, address: 0,
      phone: 0, studentNo: 0, name: 0, custom: 0
    };

    // 1. IBAN
    out = out.replace(/\bTR\d{2}[\s-]?(?:\d{4}[\s-]?){5}\d{2}\b/gi, (m) => { counts.iban++; return allocateKvkkTag("[IBAN]", m, mode); });
    // 2. Credit/Debit Card (16 digits grouped)
    out = out.replace(/(?<!\d)(?:\d{4}[\s-]){3}\d{4}(?!\d)/g, (m) => { counts.card++; return allocateKvkkTag("[KART_NO]", m, mode); });
    // 3. E-Mail & KEP
    out = out.replace(/[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}/g, (m) => { counts.email++; return allocateKvkkTag("[EPOSTA]", m, mode); });
    // 4. Foreign Student ID (98/99... 11 digits) & Turkish TCKN (11 digits)
    out = out.replace(/(?<!\d)(9[89]\d{9})(?!\d)/g, (m) => { counts.foreignId++; return allocateKvkkTag("[YABANCI_KIMLIK]", m, mode); });
    out = out.replace(/(?<!\d)([1-9]\d{10})(?!\d)/g, (m) => { counts.tc++; return allocateKvkkTag("[TC_KIMLIK]", m, mode); });
    // 5. Passport Number (explicit label or international format with context)
    out = out.replace(/((?:Pasaport(?:\s*No|\s*Numaras[ıi])?|Passport(?:\s*No)?)\s*[:\-]\s*)([A-Z0-9]{6,12})\b/gi,
      (_, lbl, val) => { counts.passport++; return `${lbl}${allocateKvkkTag("[PASAPORT_NO]", val, mode)}`; });
    // 6. Passwords / Temporary PINs / OTP Codes
    out = out.replace(/((?:Şifre|Parola|Geçici\s*Şifre|OBS\s*Şifresi|PIN|Doğrulama\s*Kodu)\s*[:\-]\s*)(\S{4,40})/gi,
      (_, lbl, val) => { counts.secret++; return `${lbl}${allocateKvkkTag("[SIFRE]", val, mode)}`; });
    // 7. e-Devlet / YOKSIS / EBYS Document Barcode & Verification Codes
    out = out.replace(/\b(?:YOK|TURKIYE|BELGE)[A-Z0-9\-]{8,26}\b/g, (m) => { counts.docBarcode++; return allocateKvkkTag("[BELGE_NO]", m, mode); });
    out = out.replace(/((?:Barkod\s*No|Doğrulama\s*Kodu|Evrak\s*Say[ıi]s[ıi])\s*[:\-]\s*)([A-Z0-9\-./]{6,32})/gi,
      (_, lbl, val) => { counts.docBarcode++; return `${lbl}${allocateKvkkTag("[BELGE_NO]", val, mode)}`; });
    // 8. Special Category Health / ICD-10 / Hospital Report Numbers (KVKK m.6)
    out = out.replace(/((?:ICD(?:-10)?|Tan[ıi]\s*Kodu|Rapor\s*No|Protokol\s*No|Medula\s*No)\s*[:\-]\s*)([A-Z0-9\-./]{3,28})/gi,
      (_, lbl, val) => { counts.health++; return `${lbl}${allocateKvkkTag("[SAGLIK_VERISI]", val, mode)}`; });
    // 9. Birth Date
    out = out.replace(/((?:Doğum\s*Tarihi|D\.\s*Tarihi)\s*[:\-]?\s*)(\d{1,2}[./-]\d{1,2}[./-]\d{2,4})/gi,
      (_, lbl, val) => { counts.birthDate++; return `${lbl}${allocateKvkkTag("[DOGUM_TARIHI]", val, mode)}`; });
    // 10. Physical Home / Residence Address
    out = out.replace(/((?:Aç[ıi]k\s*Adres|Ev\s*Adresi|İkametg[aâ]h\s*Adresi|Adres)\s*[:\-]\s*)([^\n]{12,180})/gi,
      (_, lbl, val) => { counts.address++; return `${lbl}${allocateKvkkTag("[ADRES]", val, mode)}`; });
    out = out.replace(/\b[A-ZÇĞİÖŞÜa-zçğıöşü0-9]+\s+(?:Mah\.|Mahallesi)\b[^\n]{8,130}?(?:No\s*:\s*\d+(?:\s*D(?:aire)?\s*:\s*\d+)?|[A-ZÇĞİÖŞÜa-zçğıöşü]+\s*\/\s*[A-ZÇĞİÖŞÜa-zçğıöşü]+)/gi,
      (m) => { counts.address++; return allocateKvkkTag("[ADRES]", m, mode); });
    // 11. Phone Numbers (TR Mobile, Landline, and International +XX...)
    out = out.replace(/(?<!\d)(?:\+90|0090|0)[\s.-]?\(?5\d{2}\)?[\s.-]?\d{3}[\s.-]?\d{2}[\s.-]?\d{2}(?!\d)/g,
      (m) => { counts.phone++; return allocateKvkkTag("[TELEFON]", m, mode); });
    out = out.replace(/(?<!\d)5\d{2}[\s.-]\d{3}[\s.-]\d{2}[\s.-]\d{2}(?!\d)/g,
      (m) => { counts.phone++; return allocateKvkkTag("[TELEFON]", m, mode); });
    out = out.replace(/(?<!\d)\+(?!90\b)\d{1,3}[\s.-]?\(?\d{2,4}\)?[\s.-]?\d{3,4}[\s.-]?\d{2,4}(?!\d)/g,
      (m) => { counts.phone++; return allocateKvkkTag("[TELEFON]", m, mode); });
    // 12. Student Number (explicit label or 8-10 digit 18..29 prefix)
    out = out.replace(/((?:Öğrenci\s*No|Öğrenci\s*Numaras[ıi]|Okul\s*No)\s*[:\-]\s*)(\d{7,12})/gi,
      (_, lbl, val) => { counts.studentNo++; return `${lbl}${allocateKvkkTag("[OGRENCI_NO]", val, mode)}`; });
    out = out.replace(/(?<!\d)(?:18|19|20|21|22|23|24|25|26|27|28|29)\d{6,8}(?!\d)/g,
      (m) => { counts.studentNo++; return allocateKvkkTag("[OGRENCI_NO]", m, mode); });
    // 13. Person Names (Explicit labels + Contextual greetings + Firstname ALLCAPS_SURNAME)
    out = out.replace(/((?:Ad[ıi]\s*Soyad[ıi]|Ad\s*Soyad|Öğrenci\s*Ad[ıi]|İsim\s*Soyisim|Anne\s*Ad[ıi]|Baba\s*Ad[ıi]|Veli\s*Ad[ıi])\s*[:\-]\s*)([A-ZÇĞİÖŞÜa-zçğıöşü]+(?:\s+[A-ZÇĞİÖŞÜa-zçğıöşü]+){1,3})/gi,
      (full, label, val) => {
        if (isInstitutionalPhrase(val)) return full;
        counts.name++;
        return `${label}${allocateKvkkTag("[AD_SOYAD]", val, mode)}`;
      });
    out = out.replace(/((?:Say[ıi]n|Ben|Öğrencimiz|Velisi\s+olduğum)\s+)([A-ZÇĞİÖŞÜ][a-zçğıöşü]{1,22}(?:\s+[A-ZÇĞİÖŞÜ][a-zçğıöşü]{1,22})?\s+[A-ZÇĞİÖŞÜ][A-ZÇĞİÖŞÜa-zçğıöşü]{1,22})\b/g,
      (full, prefix, val) => {
        if (isInstitutionalPhrase(val)) return full;
        counts.name++;
        return `${prefix}${allocateKvkkTag("[AD_SOYAD]", val, mode)}`;
      });
    out = out.replace(/\b([A-ZÇĞİÖŞÜ][a-zçğıöşü]{2,18}(?:\s+[A-ZÇĞİÖŞÜ][a-zçğıöşü]{2,18})?\s+[A-ZÇĞİÖŞÜ]{2,20})\b/g,
      (full, val) => {
        if (isInstitutionalPhrase(val)) return full;
        counts.name++;
        return allocateKvkkTag("[AD_SOYAD]", val, mode);
      });

    renderKvkkVaultFields();
    return { masked: out, counts };
  }

  function maskCustomPhraseInKvkk(phrase) {
    const clean = (phrase || "").trim();
    if (clean.length < 2) { showToast("Gizlemek için en az 2 karakter seçin veya yazın."); return; }
    const mode = document.getElementById("kvkkModeSelect").value;
    const tag = allocateKvkkTag("[OZEL_VERI]", clean, mode);
    const srcEl = document.getElementById("kvkkOutput").value ? document.getElementById("kvkkOutput") : document.getElementById("kvkkInput");
    const updated = srcEl.value.split(clean).join(tag);
    document.getElementById("kvkkOutput").value = updated;
    renderKvkkVaultFields();
    showToast(`"${clean}" ifadesi ${tag} olarak gizlendi.`);
  }

  const KVKK_TAG_LABELS = {
    "[AD_SOYAD]": "Ad Soyad", "[OGRENCI_NO]": "Öğrenci No", "[TC_KIMLIK]": "T.C. Kimlik No",
    "[YABANCI_KIMLIK]": "Yabancı Kimlik No", "[PASAPORT_NO]": "Pasaport No", "[TELEFON]": "Telefon",
    "[EPOSTA]": "E-Posta", "[IBAN]": "IBAN", "[KART_NO]": "Kart No", "[DOGUM_TARIHI]": "Doğum Tarihi",
    "[ADRES]": "Açık Adres", "[SAGLIK_VERISI]": "Sağlık / Rapor No", "[BELGE_NO]": "Belge Barkod No",
    "[SIFRE]": "Şifre / Kod", "[OZEL_VERI]": "Özel Gizlenen"
  };

  function renderKvkkVaultFields() {
    const grid = document.getElementById("kvkkVaultFields");
    if (!grid) return;
    const coreKeys = ["[AD_SOYAD]", "[OGRENCI_NO]", "[TC_KIMLIK]", "[TELEFON]", "[EPOSTA]", "[IBAN]"];
    const allKeys = [...coreKeys, ...Object.keys(state.kvkkVault).filter((k) => !coreKeys.includes(k))];
    grid.innerHTML = allKeys.map((tag) => {
      const base = tag.replace(/_\d+\]$/, "]");
      const lbl = KVKK_TAG_LABELS[tag] || KVKK_TAG_LABELS[base] || tag.replace(/[\[\]]/g, "");
      return `<div><label class="form-label" style="font-size:11px;">${escHtml(lbl)} <code>${escHtml(tag)}</code></label><input type="text" class="input-field input-sm vault-input" data-tag="${escHtml(tag)}" value="${escHtml(state.kvkkVault[tag] || "")}" placeholder="${escHtml(lbl)}..." /></div>`;
    }).join("");
    grid.querySelectorAll(".vault-input").forEach((inp) => inp.addEventListener("input", () => { state.kvkkVault[inp.dataset.tag] = inp.value; }));
  }

  function restoreFromVault(text) {
    let out = String(text || "");
    for (const [tag, val] of Object.entries(state.kvkkVault)) if (val && val.trim()) out = out.split(tag).join(val.trim());
    if (state.kvkkVault["[AD_SOYAD]"]) out = out.replace(/\bXXXXX\b/, state.kvkkVault["[AD_SOYAD]"]);
    return out;
  }

  function applyLocalKvkkRestore() { document.getElementById("kvkkRestoredOutput").value = restoreFromVault(document.getElementById("kvkkMaskedReplyInput").value); }

  function syncProviderFormFields() {
    const provider = document.getElementById("setAiProvider").value;
    const cfg = state.bootstrap?.settings || {};
    const panel = document.getElementById("apiKeySection");
    if (provider === "local") { panel.style.display = "none"; return; }
    panel.style.display = "block";
    document.getElementById("ollamaUrlRow").style.display = provider === "ollama" ? "block" : "none";
    document.getElementById("apiKeyInputRow").style.display = provider === "ollama" ? "none" : "block";

    const geminiRow = document.getElementById("geminiModelPresetRow"), customRow = document.getElementById("customModelRow");
    const modelInput = document.getElementById("setModelInput"), presetSel = document.getElementById("setGeminiPreset");
    if (provider === "gemini") {
      geminiRow.style.display = "block";
      const cur = cfg.geminiModel || "gemini-3.5-flash-lite";
      if (GEMINI_PRESETS.has(cur)) { presetSel.value = cur; customRow.style.display = "none"; modelInput.value = cur; }
      else { presetSel.value = "__custom__"; customRow.style.display = "block"; modelInput.value = cur; }
    } else {
      geminiRow.style.display = "none"; customRow.style.display = "block";
      if (provider === "groq") modelInput.value = cfg.groqModel || "openai/gpt-oss-120b";
      else if (provider === "openrouter") modelInput.value = cfg.openRouterModel || "google/gemma-3-27b-it:free";
      else if (provider === "ollama") modelInput.value = cfg.ollamaModel || "gemma2:9b";
    }
  }

  function getSelectedModelValue() {
    if (document.getElementById("setAiProvider").value === "gemini") {
      const p = document.getElementById("setGeminiPreset").value;
      return p === "__custom__" ? document.getElementById("setModelInput").value.trim() : p;
    }
    return document.getElementById("setModelInput").value.trim();
  }

  function autoResizeTextarea(el) { el.style.height = "auto"; el.style.height = Math.min(el.scrollHeight, 120) + "px"; }

  // =========================================================================
  // Event Binding
  // =========================================================================
  function bindEvents() {
    document.querySelectorAll(".side-nav-btn").forEach((b) => b.addEventListener("click", () => switchTab(b.dataset.tab)));
    document.querySelectorAll("[data-goto]").forEach((b) => b.addEventListener("click", () => switchTab(b.dataset.goto)));
    document.getElementById("sidebarEngineCard").addEventListener("click", () => switchTab("ayarlar"));
    document.getElementById("sideOpenFsmMailBtn").addEventListener("click", async () => { const r = await callHost("openNotebook", { profile: "mail" }); showToast(r.message || "FSMVÜ Webmail açıldı."); });

    // Topbar
    document.getElementById("topPrivacyToggleBtn").addEventListener("click", () => {
      const on = document.body.classList.toggle("privacy-shield-on");
      document.getElementById("topPrivacyToggleBtn").textContent = on ? "🔒 Gizlilik Aktif" : "👁️ Ekran Gizliliği";
      showToast(on ? "Ekran gizliliği açıldı — hassas mail başlıkları ve kasa alanları bulanıklaştırıldı." : "Ekran gizliliği kapatıldı.");
    });
    document.getElementById("topClearSessionBtn").addEventListener("click", () => {
      if (!state.activeSessionId) return;
      state.sessions = state.sessions.filter((s) => s.id !== state.activeSessionId);
      try { localStorage.setItem("fsmvu_chat_sessions_v2", JSON.stringify(state.sessions)); } catch { }
      resetChat();
      showToast("Seçili sohbet geçmişten silindi.");
    });
    document.getElementById("topNewChatBtn").addEventListener("click", () => { switchTab("asistan"); resetChat(); });
    document.getElementById("chatHistorySelect").addEventListener("change", (e) => { if (e.target.value) { switchTab("asistan"); restoreSessionById(e.target.value); } });
    document.getElementById("topQuickSearch").addEventListener("keydown", (e) => {
      if (e.key === "Enter" && e.target.value.trim()) {
        const val = e.target.value.trim(); switchTab("kutuphane");
        document.getElementById("libSearchInput").value = val; renderLibrary(); runFullTextLibrarySearch(val);
      }
    });

    // 1-Click Chat Composer KVKK Mask Button
    document.getElementById("chatMaskInputBtn").addEventListener("click", () => {
      const inp = document.getElementById("chatInput");
      if (!inp.value.trim()) { showToast("Önce mesaj kutusuna metin yazın veya yapıştırın."); return; }
      const { masked, counts } = maskPersonalData(inp.value, "labeled");
      const total = Object.values(counts).reduce((a, b) => a + b, 0);
      inp.value = masked;
      autoResizeTextarea(inp);
      showToast(total > 0 ? `🛡️ ${total} kişisel veri yerelde gizlendi — güvenle gönderebilirsiniz.` : "Gizlenecek kişisel veri tespit edilmedi.");
    });

    // Chat
    document.querySelectorAll(".starter-tab").forEach((t) => t.addEventListener("click", () => {
      state.audience = t.dataset.audience;
      document.querySelectorAll(".starter-tab").forEach((x) => x.classList.toggle("active", x === t));
      renderStarterPrompts();
    }));
    const chatInput = document.getElementById("chatInput");
    chatInput.addEventListener("input", () => autoResizeTextarea(chatInput));
    chatInput.addEventListener("keydown", (e) => { if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); sendChatMessage(chatInput.value); } });
    chatInput.addEventListener("paste", async (e) => {
      for (const item of (e.clipboardData?.items || [])) {
        if (item.type.startsWith("image/")) {
          e.preventDefault(); const blob = item.getAsFile();
          if (blob) openRedactModalFromDataUrl(await readBlobAsDataUrl(blob), blob.type);
          return;
        }
      }
    });
    document.getElementById("chatForm").addEventListener("submit", (e) => { e.preventDefault(); sendChatMessage(chatInput.value); });

    // Image Redaction
    document.getElementById("attachImgBtn").addEventListener("click", () => document.getElementById("attachImgInput").click());
    document.getElementById("attachImgInput").addEventListener("change", async (e) => { const f = e.target.files?.[0]; if (f) openRedactModalFromDataUrl(await readBlobAsDataUrl(f), f.type); });
    document.getElementById("removeAttachedImgBtn").addEventListener("click", clearAttachedImage);
    document.getElementById("editAttachedRedactBtn").addEventListener("click", () => { if (state.attachedImage) openRedactModalFromDataUrl(state.attachedImage.dataUrl, state.attachedImage.mimeType); });

    const canvas = document.getElementById("redactCanvas");
    const getPos = (ev) => { const r = canvas.getBoundingClientRect(); return { x: (ev.clientX - r.left) * (canvas.width / r.width), y: (ev.clientY - r.top) * (canvas.height / r.height) }; };
    canvas.addEventListener("mousedown", (e) => { const p = getPos(e); redactState.drawing = true; redactState.startX = p.x; redactState.startY = p.y; });
    canvas.addEventListener("mousemove", (e) => { if (!redactState.drawing) return; const p = getPos(e); redrawRedactCanvas({ x: Math.min(redactState.startX, p.x), y: Math.min(redactState.startY, p.y), w: Math.abs(p.x - redactState.startX), h: Math.abs(p.y - redactState.startY) }); });
    canvas.addEventListener("mouseup", (e) => {
      if (!redactState.drawing) return; redactState.drawing = false; const p = getPos(e);
      const box = { x: Math.min(redactState.startX, p.x), y: Math.min(redactState.startY, p.y), w: Math.abs(p.x - redactState.startX), h: Math.abs(p.y - redactState.startY) };
      if (box.w > 4 && box.h > 4) redactState.boxes.push(box); redrawRedactCanvas();
    });
    document.getElementById("redactUndoBtn").addEventListener("click", () => { redactState.boxes.pop(); redrawRedactCanvas(); });
    document.getElementById("redactCancelBtn").addEventListener("click", () => document.getElementById("redactModalBackdrop").classList.remove("open"));
    document.getElementById("redactConfirmBtn").addEventListener("click", () => { redrawRedactCanvas(); setAttachedImage(canvas.toDataURL("image/png"), "image/png", redactState.boxes.length); document.getElementById("redactModalBackdrop").classList.remove("open"); });

    document.getElementById("quotaRealLinkBtn").addEventListener("click", () => callHost("openUrl", { url: "https://aistudio.google.com/rate-limit" }));
    document.getElementById("quotaConnectApiBtn").addEventListener("click", () => switchTab("ayarlar"));
    document.getElementById("railDownloadIcsBtn").addEventListener("click", () => exportIcs(state.bootstrap?.calendar?.events || [], "FSMVU_Akademik_Takvim_2026_2027.ics"));

    // Mail Client Controls
    document.querySelectorAll(".folder-tab").forEach((t) => t.addEventListener("click", () => {
      state.mailFolder = t.dataset.folder;
      document.querySelectorAll(".folder-tab").forEach((x) => x.classList.toggle("active", x === t));
      fetchCurrentMailFolder();
    }));
    document.getElementById("mailSearchInput").addEventListener("input", renderEmailList);
    document.getElementById("mailComposeNewBtn").addEventListener("click", () => openEmailComposerModal({ heading: "Yeni E-Posta Yaz", to: "", subject: "", initialBody: "", autoGenerate: false }));
    document.getElementById("mailRefreshBtn").addEventListener("click", fetchCurrentMailFolder);
    document.getElementById("mailToggleSetupBtn").addEventListener("click", () => { const d = document.getElementById("mailSetupDrawer"); d.style.display = d.style.display === "none" ? "block" : "none"; });
    document.getElementById("mailOpenWebBtn").addEventListener("click", async () => { const r = await callHost("openNotebook", { profile: "mail" }); showToast(r.message || "FSMVÜ Webmail açıldı."); });
    document.getElementById("mailAppPassHelpBtn").addEventListener("click", () => callHost("openUrl", { url: "https://myaccount.google.com/apppasswords" }));
    document.getElementById("mailTestConnBtn").addEventListener("click", async () => {
      document.getElementById("mailSetupStatus").textContent = "Test ediliyor...";
      const r = await callHost("testMailConnection", { mailAddress: document.getElementById("mailAddrInput").value.trim(), newMailPassword: document.getElementById("mailPassInput").value.trim() });
      document.getElementById("mailSetupStatus").textContent = r.message; showToast(r.message);
    });
    document.getElementById("mailSaveConnBtn").addEventListener("click", async () => {
      const res = await callHost("saveSettings", { mailAddress: document.getElementById("mailAddrInput").value.trim(), newMailPassword: document.getElementById("mailPassInput").value.trim() });
      if (res.ok && res.bootstrap) { applyBootstrap(res.bootstrap); document.getElementById("mailPassInput").value = ""; showToast("Hesap kaydedildi, gelen kutusu açılıyor..."); fetchCurrentMailFolder(); }
    });
    document.getElementById("mailDetectSigBtn").addEventListener("click", () => detectAndFillSignature());
    document.getElementById("mailQuickManualBtn").addEventListener("click", () => {
      const pane = document.getElementById("mailDetailPane");
      pane.innerHTML = `<div class="card-box"><h3 class="card-box-title">📝 Metin Yapıştırıp Yanıt Üret</h3>
        <div class="form-row"><label class="form-label">Konu</label><input type="text" id="manSubj" class="input-field" placeholder="Örn: Bütünleme sınavı başvurusu" /></div>
        <div class="form-row"><label class="form-label">Gelen Metin</label><textarea id="manBody" class="kvkk-textarea" style="min-height:150px;"></textarea></div>
        <button type="button" class="btn btn-red" id="manGenBtn">🤖 Analiz Et &amp; Yanıt Üret</button></div><div id="mailInlineDraftBox" style="margin-top:14px;"></div>`;
      pane.querySelector("#manGenBtn").addEventListener("click", () => generateInlineDraftForEmail({ subject: pane.querySelector("#manSubj").value.trim() || "Bilgilendirme", bodyText: pane.querySelector("#manBody").value, fromName: "", fromAddress: "", messageId: "", attachments: [] }));
    });

    // Email Composer Modal
    document.getElementById("emailModalCloseBtn").addEventListener("click", () => document.getElementById("emailModalBackdrop").classList.remove("open"));
    document.getElementById("emRegenerateBtn").addEventListener("click", regenerateEmailModalDraft);
    document.getElementById("emApplyFillBtn").addEventListener("click", () => {
      const n = document.getElementById("emFillName").value.trim(), no = document.getElementById("emFillNo").value.trim();
      if (n) state.kvkkVault["[AD_SOYAD]"] = n; if (no) state.kvkkVault["[OGRENCI_NO]"] = no;
      document.getElementById("emBodyInput").value = restoreFromVault(document.getElementById("emBodyInput").value);
      showToast("Gerçek bilgiler yerel olarak yerleştirildi.");
    });
    document.getElementById("emAddAttachBtn").addEventListener("click", async () => {
      const r = await callHost("pickOutboundAttachments");
      if (!r.cancelled && r.files) { state.outboundAttachments.push(...r.files); renderOutboundAttChips(document.getElementById("emOutboundAttList"), state.outboundAttachments); }
    });
    document.getElementById("emCopyAllBtn").addEventListener("click", async () => {
      await callHost("copyText", { text: `Konu: ${document.getElementById("emSubjectInput").value}\n\n${document.getElementById("emBodyInput").value}` });
      showToast("E-posta taslağı kopyalandı.");
    });
    document.getElementById("emOpenMailtoBtn").addEventListener("click", () => {
      callHost("openUrl", { url: `mailto:${encodeURIComponent(document.getElementById("emToInput").value.trim())}?subject=${encodeURIComponent(document.getElementById("emSubjectInput").value.trim())}&body=${encodeURIComponent(document.getElementById("emBodyInput").value)}` });
    });
    document.getElementById("emSendSmtpBtn").addEventListener("click", async () => {
      const to = document.getElementById("emToInput").value.trim(), cc = document.getElementById("emCcInput").value.trim();
      const subject = document.getElementById("emSubjectInput").value.trim(), body = document.getElementById("emBodyInput").value;
      const sigId = document.getElementById("emSignatureSelect").value;
      if (!to) { showToast("Alıcı e-posta adresini girin."); return; }
      if (!window.confirm(`Bu e-postayı onaylayıp göndermek istiyor musunuz?\n\nAlıcı: ${to}\nKonu: ${subject}`)) return;
      const res = await callHost("sendApprovedEmail", { to, cc, subject, body, signatureId: sigId, attachments: state.outboundAttachments.map((f) => f.path), inReplyTo: state.emailModalContext?.inReplyTo || "" });
      showToast(res.message || (res.ok ? "Gönderildi." : "Gönderilemedi."));
      if (res.ok) document.getElementById("emailModalBackdrop").classList.remove("open");
    });

    // Signature Manager
    function updateSignatureLivePreview() {
      const box = document.getElementById("sigLivePreviewBox");
      if (!box) return;
      const imgFile = state.pendingSigImagePath ? state.pendingSigImagePath.split(/[\\/]/).pop() : "";
      const txt = document.getElementById("sigTextInput").value.trim();
      if (!imgFile && !txt && !state.pendingSigHtml) { box.style.display = "none"; box.innerHTML = ""; return; }
      box.style.display = "block";
      box.innerHTML = `<div style="font-size:11px;font-weight:700;color:#004E63;margin-bottom:4px;">İmza Önizlemesi</div>` +
        (txt ? `<div style="white-space:pre-line;font-size:12.5px;color:#1E293B;">${escHtml(txt)}</div>` : "") +
        (imgFile ? `<img src="https://imzalar.fsmvu.local/${encodeURIComponent(imgFile)}" alt="İmza görseli" />` : "");
    }

    async function detectAndFillSignature() {
      showToast("Gönderilmiş mailleriniz taranıyor (metin + görsel imza)...");
      const r = await callHost("detectMailSignature");
      showToast(r.message);
      if (r.ok && (r.detectedText || r.imagePath || r.detectedHtml)) {
        switchTab("ayarlar");
        document.getElementById("sigNameInput").value = "Mevcut Kurumsal İmzam";
        document.getElementById("sigTextInput").value = r.detectedText || "";
        state.pendingSigHtml = r.detectedHtml || "";
        if (r.imagePath) {
          state.pendingSigImagePath = r.imagePath;
          document.getElementById("sigImgNameHint").textContent = `Otomatik algılandı: ${r.imageFileName || "imza.png"}`;
          document.getElementById("sigClearImgBtn").style.display = "inline-flex";
        }
        updateSignatureLivePreview();
      }
    }
    document.getElementById("sigTextInput").addEventListener("input", updateSignatureLivePreview);
    document.getElementById("sigDetectFromSentBtn").addEventListener("click", detectAndFillSignature);
    document.getElementById("sigPickImgBtn").addEventListener("click", async () => {
      const r = await callHost("pickSignatureImage");
      if (!r.cancelled && r.ok) {
        state.pendingSigImagePath = r.imagePath;
        document.getElementById("sigImgNameHint").textContent = `Seçildi: ${r.fileName}`;
        document.getElementById("sigClearImgBtn").style.display = "inline-flex";
        updateSignatureLivePreview();
      }
    });
    document.getElementById("sigClearImgBtn").addEventListener("click", () => {
      state.pendingSigImagePath = "";
      state.pendingSigHtml = "";
      document.getElementById("sigImgNameHint").textContent = "Görsel seçilmedi";
      document.getElementById("sigClearImgBtn").style.display = "none";
      updateSignatureLivePreview();
    });
    document.getElementById("sigAddSaveBtn").addEventListener("click", async () => {
      const name = document.getElementById("sigNameInput").value.trim() || "Kurumsal İmzam";
      const textBody = document.getElementById("sigTextInput").value.trim();
      if (!textBody && !state.pendingSigImagePath && !state.pendingSigHtml) { showToast("İmza metni yazın veya imza görseli yükleyin."); return; }
      const sigs = [...getSignatures()];
      const newId = `sig_${Date.now()}`;
      sigs.push({ id: newId, name, textBody, htmlBody: state.pendingSigHtml || "", imagePath: state.pendingSigImagePath });
      const defId = getDefaultSigId() || newId;
      const res = await callHost("saveSignatures", { signatures: sigs, defaultSignatureId: defId });
      if (res.bootstrap) applyBootstrap(res.bootstrap);
      document.getElementById("sigNameInput").value = ""; document.getElementById("sigTextInput").value = "";
      state.pendingSigImagePath = ""; state.pendingSigHtml = "";
      document.getElementById("sigImgNameHint").textContent = "Görsel seçilmedi"; document.getElementById("sigClearImgBtn").style.display = "none";
      updateSignatureLivePreview();
      showToast("İmzanız kaydedildi.");
    });

    // Announcements, Library, Calendar, Sources, KVKK
    document.getElementById("annSearchInput").addEventListener("input", renderAnnouncements);
    document.getElementById("annOpenWebBtn").addEventListener("click", () => callHost("openUrl", { url: "https://ogrenci.fsm.edu.tr/Tum-Duyuru-Arsivi" }));
    document.getElementById("annSyncNowBtn").addEventListener("click", async () => {
      showToast("ogrenci.fsm.edu.tr ve fsm.edu.tr duyuruları taranıyor...");
      const res = await callHost("syncAnnouncements");
      if (res.bootstrap) applyBootstrap(res.bootstrap);
      showToast(res.message || "Duyurular güncellendi.");
    });

    let libTimer = null;
    document.getElementById("libSearchInput").addEventListener("input", (e) => { renderLibrary(); clearTimeout(libTimer); libTimer = setTimeout(() => runFullTextLibrarySearch(e.target.value), 220); });
    document.getElementById("libAddFilesBtn").addEventListener("click", () => switchTab("kaynaklar"));
    document.getElementById("libOpenFolderBtn").addEventListener("click", () => callHost("openDataFolder", { which: "sources" }));

    document.getElementById("calSearchInput").addEventListener("input", renderCalendar);
    document.getElementById("calShowPastToggle").addEventListener("change", (e) => { state.calShowPast = e.target.checked; renderCalendar(); });
    document.getElementById("calExportAllIcsBtn").addEventListener("click", () => exportIcs(state.bootstrap?.calendar?.events || [], "FSMVU_Akademik_Takvim_2026_2027.ics"));
    document.getElementById("calOpenOfficialBtn").addEventListener("click", () => callHost("openUrl", { url: state.bootstrap?.calendar?.source_url || "https://ogrenci.fsm.edu.tr/" }));

    const dz = document.getElementById("fileDropZone");
    dz.addEventListener("click", () => document.getElementById("srcImportFilesBtn").click());
    dz.addEventListener("dragover", (e) => { e.preventDefault(); dz.classList.add("dragover"); });
    dz.addEventListener("dragleave", () => dz.classList.remove("dragover"));
    dz.addEventListener("drop", async (e) => {
      e.preventDefault(); dz.classList.remove("dragover");
      const files = Array.from(e.dataTransfer?.files || []); if (!files.length) return;
      showToast(`${files.length} dosya taranıyor...`);
      const payloadFiles = [];
      for (const f of files) { const du = await readBlobAsDataUrl(f); payloadFiles.push({ name: f.name, base64: du.split(",")[1] || "" }); }
      const res = await callHost("importDroppedFiles", { category: document.getElementById("importCategoryInput").value.trim(), files: payloadFiles });
      if (res.bootstrap) applyBootstrap(res.bootstrap); if (res.result) showImportFeedback(res.result);
    });
    document.getElementById("srcImportFilesBtn").addEventListener("click", async () => { const r = await callHost("importFilesDialog", { category: document.getElementById("importCategoryInput").value.trim() }); if (!r.cancelled && r.result) { if (r.bootstrap) applyBootstrap(r.bootstrap); showImportFeedback(r.result); } });
    document.getElementById("srcImportFolderBtn").addEventListener("click", async () => { const r = await callHost("importFolderDialog", { category: document.getElementById("importCategoryInput").value.trim() }); if (!r.cancelled && r.result) { if (r.bootstrap) applyBootstrap(r.bootstrap); showImportFeedback(r.result); } });
    document.getElementById("srcImportUrlBtn").addEventListener("click", async () => {
      const url = document.getElementById("importUrlInput").value.trim(); if (!url) { showToast("Geçerli bir URL girin."); return; }
      showToast("İndiriliyor ve taranıyor..."); const r = await callHost("importFromUrl", { url, category: document.getElementById("importCategoryInput").value.trim() });
      if (r.bootstrap) applyBootstrap(r.bootstrap); if (r.result) showImportFeedback(r.result);
    });
    document.getElementById("srcExportZipBtn").addEventListener("click", async () => { const r = await callHost("exportUserZip"); if (!r.cancelled && r.ok) showToast("Kaynak paketi dışa aktarıldı."); });
    document.getElementById("srcImportZipBtn").addEventListener("click", async () => { const r = await callHost("importZipDialog"); if (!r.cancelled && r.result) { if (r.bootstrap) applyBootstrap(r.bootstrap); showImportFeedback(r.result); } });
    document.getElementById("srcOpenUserDirBtn").addEventListener("click", () => callHost("openDataFolder", { which: "user" }));

    document.getElementById("kvkkDemoBtn").addEventListener("click", () => {
      document.getElementById("kvkkInput").value = "Ad Soyad: Ahmet YILMAZ\nT.C. Kimlik No: 12345678902\nÖğrenci No: 2024123456\nDoğum Tarihi: 14.05.2003\nTelefon: 0532 555 44 33\nE-posta: ahmet.yilmaz@stu.fsm.edu.tr\nAdres: Zeyrek Mah. Fevzipaşa Cad. No: 42 Daire: 5 Fatih/İstanbul\nRapor No: HAST-2026-88412 | ICD-10: J06.9\nBarkod No: YOK9988776655\nTalep: Sağlık raporum nedeniyle Bahar yarıyılında kayıt dondurmak istiyorum.";
      document.getElementById("kvkkMaskBtn").click();
    });
    document.getElementById("kvkkClearBtn").addEventListener("click", () => { document.getElementById("kvkkInput").value = ""; document.getElementById("kvkkOutput").value = ""; });
    document.getElementById("kvkkMaskSelectionBtn").addEventListener("click", () => {
      const ta = document.getElementById("kvkkInput");
      const sel = ta.value.substring(ta.selectionStart || 0, ta.selectionEnd || 0).trim();
      if (!sel) { showToast("Önce 1. kutuda gizlemek istediğiniz kelimeyi fareyle seçin."); return; }
      maskCustomPhraseInKvkk(sel);
    });
    document.getElementById("kvkkMaskCustomWordBtn").addEventListener("click", () => {
      const inp = document.getElementById("kvkkCustomWordInput");
      maskCustomPhraseInKvkk(inp.value);
      inp.value = "";
    });
    document.getElementById("kvkkMaskBtn").addEventListener("click", () => {
      const { masked, counts } = maskPersonalData(document.getElementById("kvkkInput").value, document.getElementById("kvkkModeSelect").value);
      document.getElementById("kvkkOutput").value = masked;
      const total = Object.values(counts).reduce((a, b) => a + b, 0);
      const breakdown = [];
      if (counts.name) breakdown.push(`Ad Soyad (${counts.name})`);
      if (counts.tc) breakdown.push(`T.C. (${counts.tc})`);
      if (counts.foreignId) breakdown.push(`Yabancı Kimlik (${counts.foreignId})`);
      if (counts.passport) breakdown.push(`Pasaport (${counts.passport})`);
      if (counts.studentNo) breakdown.push(`Öğrenci No (${counts.studentNo})`);
      if (counts.phone) breakdown.push(`Telefon (${counts.phone})`);
      if (counts.email) breakdown.push(`E-Posta (${counts.email})`);
      if (counts.address) breakdown.push(`Adres (${counts.address})`);
      if (counts.health) breakdown.push(`Sağlık/Rapor (${counts.health})`);
      if (counts.birthDate) breakdown.push(`Doğum Tarihi (${counts.birthDate})`);
      if (counts.docBarcode) breakdown.push(`Belge/Barkod (${counts.docBarcode})`);
      if (counts.iban || counts.card) breakdown.push(`Finans (${counts.iban + counts.card})`);
      if (counts.secret) breakdown.push(`Şifre/Kod (${counts.secret})`);
      document.getElementById("kvkkStats").textContent = total > 0
        ? `✅ ${total} kişisel veri yerel olarak gizlendi: ${breakdown.join(" · ")}`
        : "Gizlenecek standart kişisel veri tespit edilmedi (özel kelimeler için yukarıdan seçip gizleyebilirsiniz).";
    });
    document.getElementById("kvkkCopyBtn").addEventListener("click", async () => { await callHost("copyText", { text: document.getElementById("kvkkOutput").value }); showToast("Maskelenmiş metin kopyalandı."); });
    document.getElementById("kvkkAskAiBtn").addEventListener("click", () => { const v = document.getElementById("kvkkOutput").value.trim(); if (!v) { showToast("Önce metni gizleyin."); return; } switchTab("asistan"); sendChatMessage(v); });
    document.getElementById("kvkkClearVaultBtn").addEventListener("click", () => { state.kvkkVault = {}; renderKvkkVaultFields(); showToast("Yerel kasa temizlendi."); });
    document.getElementById("kvkkRestoreBtn").addEventListener("click", () => { applyLocalKvkkRestore(); showToast("Gerçek bilgiler yerel olarak yerleştirildi."); });
    document.getElementById("kvkkCopyRestoredBtn").addEventListener("click", async () => { await callHost("copyText", { text: document.getElementById("kvkkRestoredOutput").value }); showToast("Doldurulmuş metin kopyalandı."); });

    // Settings & Updates
    document.getElementById("setAiProvider").addEventListener("change", syncProviderFormFields);
    document.getElementById("setGeminiPreset").addEventListener("change", (e) => {
      const cr = document.getElementById("customModelRow");
      if (e.target.value === "__custom__") cr.style.display = "block"; else { cr.style.display = "none"; document.getElementById("setModelInput").value = e.target.value; }
    });
    document.getElementById("openAiStudioBtn").addEventListener("click", () => callHost("openUrl", { url: "https://aistudio.google.com/apikey" }));
    document.getElementById("clearApiKeyBtn").addEventListener("click", async () => { const r = await callHost("saveSettings", { clearApiKey: true, aiProvider: "local" }); if (r.bootstrap) applyBootstrap(r.bootstrap); showToast("API anahtarı silindi."); });
    document.getElementById("testAiBtn").addEventListener("click", async () => {
      const box = document.getElementById("aiTestResult"); box.style.display = "block"; box.className = "test-status-box"; box.textContent = "Test ediliyor...";
      const r = await callHost("testAiConnection", { aiProvider: document.getElementById("setAiProvider").value, newApiKey: document.getElementById("setApiKeyInput").value.trim(), model: getSelectedModelValue(), ollamaUrl: document.getElementById("setOllamaUrl").value.trim() });
      box.className = `test-status-box ${r.ok ? "ok" : "err"}`; box.textContent = r.message;
    });
    document.getElementById("saveSettingsBtn").addEventListener("click", async () => {
      const provider = document.getElementById("setAiProvider").value, modelVal = getSelectedModelValue();
      const payload = {
        aiProvider: provider, ollamaUrl: document.getElementById("setOllamaUrl").value.trim(),
        autoSyncAnnouncements: document.getElementById("setAutoSyncAnn").checked,
        autoCheckUpdates: document.getElementById("setAutoCheckUpdates").checked,
        githubRepo: document.getElementById("setGithubRepo").value.trim(),
        minimizeToTrayOnClose: document.getElementById("setMinimizeToTray").checked
      };
      if (provider === "gemini") payload.geminiModel = modelVal;
      else if (provider === "groq") payload.groqModel = modelVal;
      else if (provider === "openrouter") payload.openRouterModel = modelVal;
      else if (provider === "ollama") payload.ollamaModel = modelVal;
      const rk = document.getElementById("setApiKeyInput").value.trim(); if (rk) payload.newApiKey = rk;
      const r = await callHost("saveSettings", payload);
      if (r.ok && r.bootstrap) { applyBootstrap(r.bootstrap); showToast("Ayarlar kaydedildi."); }
    });

    document.getElementById("updateDismissBtn").addEventListener("click", () => document.getElementById("updateBanner").style.display = "none");
    document.getElementById("updateReleasePageBtn").addEventListener("click", () => { if (state.availableUpdate?.releasePageUrl) callHost("openUrl", { url: state.availableUpdate.releasePageUrl }); });
    document.getElementById("updateInstallNowBtn").addEventListener("click", async () => {
      if (!state.availableUpdate?.downloadUrl) return;
      const btn = document.getElementById("updateInstallNowBtn"); btn.disabled = true; btn.textContent = "İndiriliyor...";
      const res = await callHost("installUpdate", { downloadUrl: state.availableUpdate.downloadUrl, sha256: state.availableUpdate.sha256 || "" });
      if (!res.ok) { btn.disabled = false; btn.textContent = "⬇️ Şimdi Güncelle"; document.getElementById("updateProgressWrap").style.display = "none"; showToast(res.message); }
    });
    document.getElementById("checkUpdatesNowBtn").addEventListener("click", async () => {
      const el = document.getElementById("updateCheckStatusText"); el.textContent = "Kontrol ediliyor...";
      const r = await callHost("checkForUpdates"); el.textContent = r.message; showToast(r.message);
      if (r.checkedOk && r.hasUpdate) showUpdateBanner(r);
    });

    document.getElementById("drawerCloseBtn").addEventListener("click", closeDocumentDrawer);
    document.getElementById("docDrawerBackdrop").addEventListener("click", (e) => { if (e.target.id === "docDrawerBackdrop") closeDocumentDrawer(); });
    document.getElementById("drawerOpenExternalBtn").addEventListener("click", () => { if (state.activeDrawerDoc) callHost("openDocumentExternal", { docId: state.activeDrawerDoc.id }); });
    document.getElementById("drawerOpenUrlBtn").addEventListener("click", () => { if (state.activeDrawerDoc?.sourceUrl) callHost("openUrl", { url: state.activeDrawerDoc.sourceUrl }); });
  }

  document.addEventListener("DOMContentLoaded", async () => {
    bindEvents(); loadChatSessions();
    try { applyBootstrap(await callHost("bootstrap")); }
    catch (err) { showToast(`Başlatma uyarısı: ${err.message}`); }
  });
})();
