/* FSMVU Ogrenci Isleri Mevzuat Asistani v2.0 — Desktop UI Controller */
(() => {
  "use strict";

  const GEMINI_PRESETS = new Set([
    "gemini-3.5-flash-lite", "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.6-flash", "gemini-3.1-flash-lite"
  ]);

  const state = {
    bootstrap: null,
    activeTab: "asistan",
    audience: "personel",
    nbAudience: "personel",
    chatHistory: [],
    sessions: [],
    activeSessionId: null,
    attachedImage: null, // { dataUrl, mimeType }
    libCategory: "Tümü",
    annBoard: "Tümü",
    calPeriod: "Tümü",
    calShowPast: false,
    activeDrawerDoc: null,
    // Mail state
    emails: [],
    mailCategory: "Tümü",
    selectedEmail: null,
    emailModalContext: null,
    // Local RAM-only KVKK vault (never sent to network!)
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
    notebook: "NotebookLM (Çift Hesap)",
    kaynaklar: "Kaynak Ekle ve Güncelle",
    kvkk: "KVKK Veri Gizle ve Geri Doldur",
    ayarlar: "Yapay Zekâ ve Uygulama Ayarları"
  };

  // =========================================================================
  // Native WebView2 Bridge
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
      if (msg.type === "navigateTab" && msg.tab) {
        switchTab(msg.tab);
        return;
      }
      if (msg.type === "announcementsUpdated" && msg.bootstrap) {
        applyBootstrap(msg.bootstrap);
        if (msg.added > 0) showToast(`📢 ${msg.added} yeni FSMVÜ duyurusu otomatik eklendi.`);
        return;
      }
      if (msg.type === "updateAvailable" && msg.update) {
        showUpdateBanner(msg.update);
        return;
      }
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

  let toastTimer = null;
  function showToast(msg) {
    const el = document.getElementById("toastBox");
    el.textContent = msg;
    el.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.remove("show"), 3400);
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

    // Single-line clean sidebar engine status
    const isCloud = (cfg.aiProvider || "local") !== "local" && (cfg.aiProvider === "ollama" || cfg.hasApiKey);
    document.getElementById("engineStatusTitle").textContent = formatShortEngineTitle(cfg);
    document.getElementById("engineStatusSub").textContent = isCloud ? "0 TL Ücretsiz Katman · Aktif" : "0 TL · Çevrimdışı Hazır";

    // Quota Strip
    renderQuotaStrip(data.quota, cfg);

    // NotebookLM
    document.getElementById("nbCorpTitle").textContent = cfg.corporateAccountHint || "fsmvuoid@gmail.com";
    document.getElementById("nbUrlQuickInput").value = cfg.notebookUrl || "";
    updateProfileBadge("nbCorpStatus", cfg.corporateProfileActive);
    updateProfileBadge("nbPersStatus", cfg.personalProfileActive);

    // Mail setup status
    document.getElementById("mailAddrInput").value = cfg.mailAddress || "";
    const mailPill = document.getElementById("mailConnStatusPill");
    if (cfg.mailAddress && cfg.hasMailPassword) {
      mailPill.textContent = `● ${cfg.mailAddress}`;
      mailPill.classList.add("connected");
    } else {
      mailPill.textContent = "Bağlı Değil (Webmail veya IMAP)";
      mailPill.classList.remove("connected");
    }

    // Settings Form
    document.getElementById("setAiProvider").value = cfg.aiProvider || "local";
    document.getElementById("setOllamaUrl").value = cfg.ollamaUrl || "http://localhost:11434";
    document.getElementById("setNotebookUrl").value = cfg.notebookUrl || "";
    document.getElementById("setCorpAccount").value = cfg.corporateAccountHint || "fsmvuoid@gmail.com";
    document.getElementById("setMailSignature").value = cfg.mailSignature || "";
    document.getElementById("setAutoSyncAnn").checked = cfg.autoSyncAnnouncements !== false;
    document.getElementById("setAutoCheckUpdates").checked = cfg.autoCheckUpdates !== false;
    document.getElementById("setGithubRepo").value = cfg.githubRepo || "mrmahmutgok/fsmvu-mevzuat-asistani";
    document.getElementById("sidebarVersion").textContent = `v${data.appVersion || "2.1.0"} · KVKK Korumalı`;
    document.getElementById("updateCheckStatusText").textContent = `Mevcut sürüm: v${data.appVersion || "2.1.0"}`;
    document.getElementById("setMinimizeToTray").checked = cfg.minimizeToTrayOnClose !== false;
    document.getElementById("setApiKeyInput").value = "";
    document.getElementById("setApiKeyStatus").textContent = cfg.hasApiKey
      ? `Kayıtlı şifreli anahtar mevcut (${cfg.apiKeyMasked})`
      : "Kayıtlı anahtar yok — Dahili çevrimdışı motor her zaman çalışır.";
    syncProviderFormFields();

    // Render sections
    renderStarterPrompts();
    renderRailUpcomingDates();
    renderRailLatestAnnouncements();
    renderAnnouncements();
    renderLibrary();
    renderCalendar();
    renderNotebookPrompts();
    renderUserDocsList();
    renderKvkkVaultFields();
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
      txt.textContent = provider === "ollama"
        ? `Yerel Ollama (${cfg.ollamaModel}) · Sınırsız`
        : "Dahili Çevrimdışı Motor · Sınırsız (0 TL)";
      barTrack.style.display = "none";
      realLink.style.display = "none";
      connectBtn.style.display = "inline";
      return;
    }

    connectBtn.style.display = "none";
    realLink.style.display = provider === "gemini" ? "inline" : "none";
    barTrack.style.display = "block";

    const used = q?.usedToday ?? 0;
    const limit = q?.dailyLimit ?? 500;
    const rpm = q?.usedLastMinute ?? 0;
    const rpmLim = q?.rpmLimit ?? 15;
    const lastTok = (q?.lastPromptTokens ?? 0) + (q?.lastOutputTokens ?? 0);
    const pct = Math.min(100, Math.round((used / Math.max(1, limit)) * 100));

    barFill.style.width = `${Math.max(3, pct)}%`;
    if (q?.rateLimitedNow || pct >= 90) {
      dot.className = "quota-mode-dot full";
      barFill.style.background = "#F5333F";
    } else if (pct >= 65) {
      dot.className = "quota-mode-dot warn";
      barFill.style.background = "#EAB308";
    } else {
      dot.className = "quota-mode-dot";
      barFill.style.background = "#2F9E44";
    }

    const tokPart = lastTok > 0 ? ` · Son: ${lastTok.toLocaleString("tr-TR")} token` : "";
    const resetPart = q?.resetCountdownText ? ` · Sıfırlanma: ${q.resetCountdownText}` : "";
    const warnPart = q?.rateLimitedNow ? " (Kota Dolu → Çevrimdışı)" : "";
    txt.textContent = `Bugün: ${used}/${limit} mesaj · 1dk: ${rpm}/${rpmLim}${tokPart}${resetPart}${warnPart}`;
  }

  function showUpdateBanner(u) {
    state.availableUpdate = u;
    document.getElementById("updateBannerTitle").textContent = `v${u.latestVersion} sürümü hazır (Mevcut: v${u.currentVersion})`;
    const firstNote = String(u.releaseNotes || "").replace(/\r\n/g, " ").replace(/[#*`]/g, "").trim();
    document.getElementById("updateBannerNotes").textContent = firstNote ? `— ${firstNote.slice(0, 110)}${firstNote.length > 110 ? "…" : ""}` : "";
    document.getElementById("updateBanner").style.display = "flex";
  }

  function updateProfileBadge(elId, isActive) {
    const el = document.getElementById(elId);
    if (!el) return;
    el.textContent = isActive ? "● Kayıtlı Oturum Hazır" : "İlk Giriş Bekleniyor";
    el.classList.toggle("active", !!isActive);
  }

  // =========================================================================
  // Chat History Persistence (LocalStorage)
  // =========================================================================
  function loadChatSessions() {
    try {
      state.sessions = JSON.parse(localStorage.getItem("fsmvu_chat_sessions_v2") || "[]");
    } catch { state.sessions = []; }
    renderSessionDropdown();
  }

  function saveCurrentSession() {
    if (state.chatHistory.length === 0) return;
    const firstUser = state.chatHistory.find((m) => m.role === "user")?.content || "Sohbet";
    const title = firstUser.slice(0, 42) + (firstUser.length > 42 ? "…" : "");
    if (!state.activeSessionId) state.activeSessionId = `s_${Date.now()}`;

    const idx = state.sessions.findIndex((s) => s.id === state.activeSessionId);
    const entry = { id: state.activeSessionId, title, updatedAt: Date.now(), turns: state.chatHistory.slice(-24) };
    if (idx >= 0) state.sessions[idx] = entry;
    else state.sessions.unshift(entry);

    state.sessions = state.sessions.slice(0, 15);
    try { localStorage.setItem("fsmvu_chat_sessions_v2", JSON.stringify(state.sessions)); } catch { }
    renderSessionDropdown();
  }

  function renderSessionDropdown() {
    const sel = document.getElementById("chatHistorySelect");
    const opts = [`<option value="">Aktif Sohbet</option>`];
    for (const s of state.sessions) {
      opts.push(`<option value="${escHtml(s.id)}" ${s.id === state.activeSessionId ? "selected" : ""}>${escHtml(s.title)}</option>`);
    }
    sel.innerHTML = opts.join("");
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
      if (t.role === "user") {
        lastQ = t.content;
        appendUserBubble(t.content, null);
      } else {
        appendAssistantBubble({ answerMarkdown: t.content, modeLabel: "Kayıtlı Sohbet", citations: [], followUps: [] }, lastQ);
      }
    }
  }

  // =========================================================================
  // Interactive Chatbot + Multimodal Image + Two-Way KVKK + Email Draft
  // =========================================================================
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
        question,
        history: state.chatHistory.slice(-6),
        imageBase64: img?.dataUrl || null,
        imageMimeType: img?.mimeType || null
      });

      loadingRow.remove();
      appendAssistantBubble(resp, question || "Ekran görüntüsü talebi");

      state.chatHistory.push({ role: "user", content: question || "[Ekran Görüntüsü]" });
      state.chatHistory.push({ role: "assistant", content: resp.answerMarkdown || "" });
      saveCurrentSession();

      if (resp.quota) renderQuotaStrip(resp.quota, state.bootstrap?.settings);
    } catch (err) {
      loadingRow.remove();
      appendAssistantBubble({
        answerMarkdown: `Üzgünüm, yanıt oluşturulurken hata oluştu: \`${err.message}\``,
        modeLabel: "Hata",
        citations: [],
        followUps: []
      }, question);
    } finally {
      sendBtn.disabled = false;
      input.focus();
    }
  }

  function appendUserBubble(text, imgDataUrl) {
    const container = document.getElementById("chatMessages");
    const row = document.createElement("div");
    row.className = "msg-row user";
    const imgHtml = imgDataUrl ? `<img src="${imgDataUrl}" class="user-sent-thumb" alt="Ekli ekran görüntüsü" />` : "";
    row.innerHTML = `<div class="msg-avatar">SİZ</div><div class="msg-bubble">${imgHtml}${escHtml(text)}</div>`;
    container.appendChild(row);
    container.scrollTop = container.scrollHeight;
  }

  function appendTypingBubble(hasImg) {
    const container = document.getElementById("chatMessages");
    const row = document.createElement("div");
    row.className = "msg-row assistant";
    row.innerHTML = `
      <div class="msg-avatar"><img src="assets/fsmvu-logo.png" alt="FSMVÜ" /></div>
      <div class="msg-bubble">
        <div class="typing-dots"><span></span><span></span><span></span></div>
        <div style="font-size:12px;color:#64748B;margin-top:4px;">${hasImg ? "Ekran görüntüsü okunuyor ve FSMVÜ mevzuatıyla karşılaştırılıyor..." : "FSMVÜ mevzuatı, güncel duyurular ve takvim taranıyor..."}</div>
      </div>`;
    container.appendChild(row);
    container.scrollTop = container.scrollHeight;
    return row;
  }

  function appendAssistantBubble(resp, originalQuestion) {
    const container = document.getElementById("chatMessages");
    const row = document.createElement("div");
    row.className = "msg-row assistant";

    const citations = resp.citations || [];
    const citeHtml = citations.length > 0
      ? `<div class="citations-block">
           <div class="citations-title">Dayanak Kaynaklar (Açmak İçin Tıklayın)</div>
           <div class="citations-grid">
             ${citations.map((c, idx) => `
               <button type="button" class="citation-chip" data-cite-idx="${idx}">
                 <span class="cite-tag ${c.isAnnouncement ? "ann" : ""}">${escHtml(c.fileType || "PDF")}</span>
                 <span>${escHtml(c.title)}${c.fileType === "PDF" ? ` (s.${c.page})` : ""}</span>
               </button>`).join("")}
           </div>
         </div>` : "";

    const followHtml = (resp.followUps || []).length > 0
      ? `<div class="followup-row">${resp.followUps.map((f) => `<button type="button" class="followup-chip">${escHtml(f)}</button>`).join("")}</div>` : "";

    const fallbackHtml = resp.fallbackNotice ? `<div class="fallback-notice">${escHtml(resp.fallbackNotice)}</div>` : "";
    const hasMaskedTokens = /\[(?:AD_SOYAD|TC_KIMLIK|OGRENCI_NO|TELEFON|EPOSTA|IBAN)\]|XXXXX/.test(resp.answerMarkdown || "");

    const actionsHtml = resp.isSmallTalk ? "" : `
      <div class="msg-actions-bar">
        <button type="button" class="btn btn-outline btn-sm btn-copy-ans">Kopyala</button>
        <button type="button" class="btn btn-teal-soft btn-sm btn-draft-mail">✉️ E-Posta Yanıtı Hazırla</button>
        ${hasMaskedTokens ? `<button type="button" class="btn btn-outline btn-sm btn-restore-kvkk">🔓 Verileri Geri Doldur</button>` : ""}
        ${resp.suggestNotebookLm ? `<button type="button" class="btn btn-outline btn-sm btn-ask-nb">NotebookLM'de Sor ↗</button>` : ""}
      </div>`;

    row.innerHTML = `
      <div class="msg-avatar"><img src="assets/fsmvu-logo.png" alt="FSMVÜ" /></div>
      <div class="msg-bubble">
        <div class="msg-meta">
          <span class="mode-badge">${escHtml(resp.modeLabel || "FSMVÜ Asistanı")}</span>
          <span>${new Date().toLocaleTimeString("tr-TR", { hour: "2-digit", minute: "2-digit" })}</span>
        </div>
        ${fallbackHtml}
        <div class="msg-markdown">${renderSimpleMarkdown(resp.answerMarkdown)}</div>
        ${citeHtml}
        ${actionsHtml}
        ${followHtml}
      </div>`;

    row.querySelectorAll(".citation-chip").forEach((btn) =>
      btn.addEventListener("click", () => {
        const c = citations[Number(btn.dataset.citeIdx)];
        if (c) openDocumentDrawer(c.docId, c.page || 1);
      }));

    row.querySelector(".btn-copy-ans")?.addEventListener("click", async () => {
      await callHost("copyText", { text: resp.answerMarkdown || "" });
      showToast("Yanıt kopyalandı.");
    });

    row.querySelector(".btn-draft-mail")?.addEventListener("click", () => {
      openEmailComposerModal({
        to: state.kvkkVault["[EPOSTA]"] || "",
        subject: originalQuestion.slice(0, 80),
        incomingMessage: originalQuestion,
        senderName: state.kvkkVault["[AD_SOYAD]"] || "",
        existingAnswer: resp.answerMarkdown || ""
      });
    });

    row.querySelector(".btn-restore-kvkk")?.addEventListener("click", () => {
      document.getElementById("kvkkMaskedReplyInput").value = resp.answerMarkdown || "";
      switchTab("kvkk");
      applyLocalKvkkRestore();
      showToast("Yanıt KVKK Geri Doldurma alanına aktarıldı.");
    });

    row.querySelector(".btn-ask-nb")?.addEventListener("click", async () => {
      await callHost("copyText", { text: originalQuestion });
      await callHost("openNotebook", { profile: "corporate" });
      showToast("Soru kopyalandı ve Kurumsal NotebookLM açıldı.");
    });

    row.querySelectorAll(".followup-chip").forEach((chip) =>
      chip.addEventListener("click", () => sendChatMessage(chip.textContent)));

    container.appendChild(row);
    container.scrollTop = container.scrollHeight;
  }

  function resetChat() {
    state.chatHistory = [];
    state.activeSessionId = null;
    const container = document.getElementById("chatMessages");
    const welcome = document.getElementById("chatWelcome");
    container.querySelectorAll(".msg-row").forEach((el) => el.remove());
    if (welcome) welcome.style.display = "block";
    renderSessionDropdown();
  }

  // =========================================================================
  // Local Image Paste (Ctrl+V) + KVKK Black-Bar Redaction Canvas
  // =========================================================================
  const redactState = { img: null, boxes: [], drawing: false, startX: 0, startY: 0, mime: "image/png" };

  function openRedactModalFromDataUrl(dataUrl, mimeType) {
    const img = new Image();
    img.onload = () => {
      redactState.img = img;
      redactState.boxes = [];
      redactState.mime = mimeType || "image/png";
      const canvas = document.getElementById("redactCanvas");
      const maxW = 680;
      const scale = img.width > maxW ? maxW / img.width : 1;
      canvas.width = Math.round(img.width * scale);
      canvas.height = Math.round(img.height * scale);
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
    if (previewBox) {
      ctx.fillStyle = "rgba(245, 51, 63, 0.45)";
      ctx.fillRect(previewBox.x, previewBox.y, previewBox.w, previewBox.h);
    }
  }

  function setAttachedImage(dataUrl, mimeType, redactedCount) {
    state.attachedImage = { dataUrl, mimeType };
    document.getElementById("attachedImgThumb").src = dataUrl;
    document.getElementById("attachedImgNote").textContent = redactedCount > 0
      ? `${redactedCount} alan siyah bantla kapatıldı · Gönderime hazır`
      : "Görsel eklendi · Sorunuzu yazıp Gönder'e basın";
    document.getElementById("attachedImgBar").style.display = "flex";
  }

  function clearAttachedImage() {
    state.attachedImage = null;
    document.getElementById("attachedImgBar").style.display = "none";
    document.getElementById("attachImgInput").value = "";
  }

  function readBlobAsDataUrl(blob) {
    return new Promise((res, rej) => {
      const r = new FileReader();
      r.onload = () => res(r.result);
      r.onerror = rej;
      r.readAsDataURL(blob);
    });
  }

  // =========================================================================
  // Email Center (@fsm.edu.tr IMAP/SMTP + Auto-Categorize + AI Draft)
  // =========================================================================
  function renderEmailCategoryBar() {
    const bar = document.getElementById("mailCategoryBar");
    const counts = { "Tümü": state.emails.length };
    for (const m of state.emails) {
      counts[m.category] = (counts[m.category] || 0) + 1;
    }
    const cats = Object.keys(counts);
    bar.innerHTML = cats.map((c) => `
      <button type="button" class="cat-pill ${c === state.mailCategory ? "active" : ""}" data-mcat="${escHtml(c)}">
        ${escHtml(c)} (${counts[c]})
      </button>`).join("");
    bar.querySelectorAll(".cat-pill").forEach((b) =>
      b.addEventListener("click", () => { state.mailCategory = b.dataset.mcat; renderEmailList(); }));
  }

  function renderEmailList() {
    renderEmailCategoryBar();
    const pane = document.getElementById("mailListPane");
    const filtered = state.emails.filter((m) => state.mailCategory === "Tümü" || m.category === state.mailCategory);

    const badge = document.getElementById("navMailBadge");
    if (state.emails.length > 0) {
      badge.textContent = state.emails.length;
      badge.style.display = "inline-block";
    }

    if (filtered.length === 0) {
      pane.innerHTML = `<div class="empty-state-box"><div class="empty-ico">📭</div><h3>İleti Bulunamadı</h3><p>Gelen kutusunu yenileyin veya başka bir kategori seçin.</p></div>`;
      return;
    }

    pane.innerHTML = filtered.map((m) => `
      <div class="mail-item ${state.selectedEmail?.uid === m.uid ? "active" : ""}" data-uid="${escHtml(m.uid)}">
        <div class="mail-item-top">
          <span class="mail-sender">${m.isUnread ? "● " : ""}${escHtml(m.fromName)}</span>
          <span class="mail-date">${escHtml(m.dateDisplay)}</span>
        </div>
        <div class="mail-subj">${escHtml(m.subject)}</div>
        <div class="mail-prev">${escHtml(m.preview)}</div>
        <span class="mail-cat-chip">${escHtml(m.category)}</span>
      </div>`).join("");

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

    pane.innerHTML = `
      <div class="card-box">
        <div class="doc-card-top" style="margin-bottom:8px;">
          <span class="doc-cat-tag">${escHtml(m.category)}</span>
          <span class="doc-meta-line">${escHtml(m.dateDisplay)}</span>
        </div>
        <h3 style="margin:0 0 6px;font-size:18px;color:#02141C;">${escHtml(m.subject)}</h3>
        <div class="doc-meta-line" style="margin-bottom:14px;"><strong>Gönderen:</strong> ${escHtml(m.fromName)} &lt;${escHtml(m.fromAddress)}&gt;</div>
        <div style="background:#F8FAFC;border:1px solid #E2E8F0;border-radius:12px;padding:14px;white-space:pre-wrap;font-size:13.5px;max-height:260px;overflow-y:auto;">${escHtml(m.bodyText)}</div>
        <div class="btn-group-wrap" style="margin-top:14px;">
          <button type="button" class="btn btn-red" id="mailAiAnalyzeBtn">🤖 KVKK Gizle, Oku &amp; Yanıt Taslağı Üret</button>
          <button type="button" class="btn btn-teal-soft" id="mailAskInChatBtn">💬 Sohbette Detaylı İncele</button>
        </div>
      </div>
      <div id="mailInlineDraftBox" style="margin-top:14px;"></div>`;

    pane.querySelector("#mailAiAnalyzeBtn").addEventListener("click", () => generateInlineDraftForEmail(m));
    pane.querySelector("#mailAskInChatBtn").addEventListener("click", () => {
      const { masked } = maskPersonalData(`${m.subject}\n\n${m.bodyText}`, "labeled");
      switchTab("asistan");
      sendChatMessage(`Aşağıdaki gelen e-postayı FSMVÜ mevzuatı ve güncel duyurulara göre inceleyip nasıl cevap vermemiz gerektiğini özetle:\n\n${masked}`);
    });
  }

  async function generateInlineDraftForEmail(m) {
    const box = document.getElementById("mailInlineDraftBox");
    box.innerHTML = `<div class="card-box"><div class="typing-dots"><span></span><span></span><span></span></div> <span style="font-size:12.5px;color:#64748B;">Kişisel veriler yerel gizleniyor, 50 mevzuat belgesi + güncel duyurular taranıp yanıt taslağı hazırlanıyor...</span></div>`;

    // Mask student PII locally BEFORE calling AI!
    const { masked } = maskPersonalData(m.bodyText, "labeled");
    if (m.fromName) state.kvkkVault["[AD_SOYAD]"] = m.fromName;
    if (m.fromAddress) state.kvkkVault["[EPOSTA]"] = m.fromAddress;

    try {
      const draft = await callHost("draftEmail", {
        subject: m.subject,
        message: masked,
        senderName: "[AD_SOYAD]",
        tone: "ogrenci",
        existingAnswer: ""
      });

      if (draft.quota) renderQuotaStrip(draft.quota, state.bootstrap?.settings);

      // Automatically restore student's real name locally for review!
      const restoredBody = restoreFromVault(draft.body || "");

      box.innerHTML = `
        <div class="card-box">
          <div class="card-box-head-flex" style="margin-bottom:10px;">
            <h3 class="card-box-title" style="margin:0;">✉️ Hazır Yanıt Taslağı (Onayınız Olmadan Gönderilmez)</h3>
            <span class="mode-badge">${escHtml(draft.modeLabel || "")}</span>
          </div>
          <div class="form-row">
            <label class="form-label">Alıcı</label>
            <input type="email" id="inlineReplyTo" class="input-field" value="${escHtml(m.fromAddress)}" />
          </div>
          <div class="form-row">
            <label class="form-label">Konu</label>
            <input type="text" id="inlineReplySubj" class="input-field" value="${escHtml(draft.subject)}" />
          </div>
          <div class="form-row">
            <label class="form-label">Yanıt Metni (İnceleyip Düzenleyebilirsiniz)</label>
            <textarea id="inlineReplyBody" class="kvkk-textarea" style="min-height:220px;">${escHtml(restoredBody)}</textarea>
          </div>
          <div class="btn-group-wrap">
            <button type="button" class="btn btn-red" id="inlineSendApproveBtn">✅ İnceledim, Onaylıyorum — Gönder</button>
            <button type="button" class="btn btn-outline" id="inlineCopyDraftBtn">📋 Kopyala</button>
          </div>
        </div>`;

      box.querySelector("#inlineCopyDraftBtn").addEventListener("click", async () => {
        await callHost("copyText", { text: box.querySelector("#inlineReplyBody").value });
        showToast("Taslak panoya kopyalandı.");
      });

      box.querySelector("#inlineSendApproveBtn").addEventListener("click", async () => {
        const to = box.querySelector("#inlineReplyTo").value.trim();
        const subj = box.querySelector("#inlineReplySubj").value.trim();
        const body = box.querySelector("#inlineReplyBody").value;
        if (!window.confirm(`Bu e-postayı gerçekten göndermek istiyor musunuz?\n\nAlıcı: ${to}\nKonu: ${subj}`)) return;

        showToast("E-posta gönderiliyor...");
        const res = await callHost("sendApprovedEmail", { to, subject: subj, body, inReplyTo: m.messageId });
        showToast(res.message || (res.ok ? "E-posta gönderildi." : "Gönderim başarısız."));
      });
    } catch (err) {
      box.innerHTML = `<div class="card-box" style="color:#B91C1C;">Taslak üretilemedi: ${escHtml(err.message)}</div>`;
    }
  }

  // Standalone Email Composer Modal (triggered from Chat bubbles OR Mail toolbar)
  async function openEmailComposerModal(ctx) {
    state.emailModalContext = ctx;
    document.getElementById("emToInput").value = ctx.to || "";
    document.getElementById("emSubjectInput").value = ctx.subject || "FSMVÜ Öğrenci İşleri Bilgilendirme";
    document.getElementById("emBodyInput").value = "Kurumsal yanıt taslağı hazırlanıyor...";
    document.getElementById("emFillName").value = ctx.senderName || state.kvkkVault["[AD_SOYAD]"] || "";
    document.getElementById("emFillNo").value = state.kvkkVault["[OGRENCI_NO]"] || "";
    document.getElementById("emailModalBackdrop").classList.add("open");
    await regenerateEmailModalDraft();
  }

  async function regenerateEmailModalDraft() {
    const ctx = state.emailModalContext || {};
    const tone = document.getElementById("emToneSelect").value;
    document.getElementById("emBodyInput").value = "Resmî mevzuat dayanaklı e-posta taslağı hazırlanıyor...";
    try {
      const draft = await callHost("draftEmail", {
        subject: ctx.subject || "",
        message: ctx.incomingMessage || "",
        senderName: "[AD_SOYAD]",
        tone,
        existingAnswer: ctx.existingAnswer || ""
      });
      if (draft.quota) renderQuotaStrip(draft.quota, state.bootstrap?.settings);
      document.getElementById("emSubjectInput").value = draft.subject || ctx.subject || "";
      document.getElementById("emBodyInput").value = restoreFromVault(draft.body || "");
    } catch (err) {
      document.getElementById("emBodyInput").value = `Taslak hazırlanamadı: ${err.message}`;
    }
  }

  // =========================================================================
  // Live University Announcements View
  // =========================================================================
  function renderRailLatestAnnouncements() {
    const anns = (state.bootstrap?.announcements || []).slice(0, 3);
    const list = document.getElementById("railLatestAnns");
    if (anns.length === 0) {
      list.innerHTML = `<div class="rail-date-item">Duyurular senkronize ediliyor...</div>`;
      return;
    }
    list.innerHTML = anns.map((a) => `
      <div class="rail-date-item" data-ann-id="${escHtml(a.id)}">
        <div class="rail-date-when">${escHtml(a.dateDisplay)} · ${escHtml(a.sourceBoard)}</div>
        <div class="rail-date-title">${escHtml(a.title)}</div>
      </div>`).join("");
    list.querySelectorAll(".rail-date-item").forEach((el) =>
      el.addEventListener("click", () => openAnnouncementDrawer(el.dataset.annId)));
  }

  function renderAnnouncements() {
    const anns = state.bootstrap?.announcements || [];
    const lastSync = state.bootstrap?.announcementsLastSync || "";
    if (lastSync) {
      document.getElementById("annSyncMeta").textContent =
        `Son otomatik tarama: ${lastSync} · ${anns.length} güncel resmî duyuru yapay zekâ dizinine dahil edildi.`;
    }

    const boards = ["Tümü", "Öğrenci İşleri", "FSMVÜ Genel"];
    const pills = document.getElementById("annBoardPills");
    pills.innerHTML = boards.map((b) =>
      `<button type="button" class="cat-pill ${b === state.annBoard ? "active" : ""}" data-board="${escHtml(b)}">${escHtml(b)}</button>`).join("");
    pills.querySelectorAll(".cat-pill").forEach((p) =>
      p.addEventListener("click", () => { state.annBoard = p.dataset.board; renderAnnouncements(); }));

    const q = normTR(document.getElementById("annSearchInput").value.trim());
    const filtered = anns.filter((a) => {
      if (state.annBoard !== "Tümü" && a.sourceBoard !== state.annBoard) return false;
      if (!q) return true;
      return normTR(`${a.title} ${a.summary} ${a.category} ${a.dateDisplay}`).includes(q);
    });

    const grid = document.getElementById("annGrid");
    if (filtered.length === 0) {
      grid.innerHTML = `<div class="card-box">Eşleşen duyuru bulunamadı.</div>`;
      return;
    }

    grid.innerHTML = filtered.map((a) => `
      <article class="ann-card">
        <div class="ann-top">
          <span class="doc-cat-tag">${escHtml(a.sourceBoard)}</span>
          <span class="ann-date-badge">${escHtml(a.dateDisplay)}</span>
        </div>
        <h3 style="margin:0;font-size:15px;color:#02141C;">${escHtml(a.title)}</h3>
        <p class="doc-summary">${escHtml(a.summary)}</p>
        <div class="doc-actions">
          <button type="button" class="btn btn-teal btn-sm ann-read-btn" data-id="${escHtml(a.id)}">Duyuruyu Oku</button>
          <button type="button" class="btn btn-teal-soft btn-sm ann-ask-btn" data-title="${escHtml(a.title)}">Asistana Sor</button>
          <button type="button" class="btn btn-outline btn-icon-sm ann-url-btn" data-url="${escHtml(a.url)}" title="Resmî sayfada aç">↗</button>
        </div>
      </article>`).join("");

    grid.querySelectorAll(".ann-read-btn").forEach((b) => b.addEventListener("click", () => openAnnouncementDrawer(b.dataset.id)));
    grid.querySelectorAll(".ann-ask-btn").forEach((b) => b.addEventListener("click", () => {
      switchTab("asistan");
      sendChatMessage(`"${b.dataset.title}" duyurusundaki önemli detaylar ve tarihler nelerdir?`);
    }));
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
    const textBox = document.getElementById("drawerTextContent");
    textBox.style.display = "block";
    textBox.textContent = `${a.title}\nTarih: ${a.dateDisplay} | Birim: ${a.category}\n\n${a.content}`;
    document.getElementById("docDrawerBackdrop").classList.add("open");
  }

  // =========================================================================
  // Document Viewer & Library
  // =========================================================================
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
    const textBox = document.getElementById("drawerTextContent");

    if (doc.fileType === "PDF") {
      const host = doc.isUserAdded ? "kullanici.fsmvu.local" : "kaynaklar.fsmvu.local";
      const encodedPath = doc.relativePath.split("/").map(encodeURIComponent).join("/");
      pdfFrame.src = `https://${host}/${encodedPath}#page=${page}`;
      pdfFrame.style.display = "block";
      textBox.style.display = "none";
    } else {
      pdfFrame.style.display = "none";
      pdfFrame.src = "about:blank";
      textBox.style.display = "block";
      textBox.textContent = "Yükleniyor...";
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

    pills.innerHTML = cats.map((c) =>
      `<button type="button" class="cat-pill ${c === state.libCategory ? "active" : ""}" data-cat="${escHtml(c)}">${escHtml(c)}</button>`).join("");
    pills.querySelectorAll(".cat-pill").forEach((p) =>
      p.addEventListener("click", () => { state.libCategory = p.dataset.cat; renderLibrary(); }));

    const q = normTR(document.getElementById("libSearchInput").value.trim());
    const filtered = docs.filter((d) => {
      if (state.libCategory !== "Tümü" && d.category !== state.libCategory) return false;
      if (!q) return true;
      return normTR(`${d.title} ${d.category} ${d.summary}`).includes(q);
    });

    const grid = document.getElementById("libraryDocGrid");
    if (filtered.length === 0) {
      grid.innerHTML = `<div class="card-box">Eşleşen belge bulunamadı.</div>`;
      return;
    }

    grid.innerHTML = filtered.map((d) => {
      const kbSize = Math.max(1, Math.round((d.sizeBytes || 0) / 1024));
      return `
        <article class="doc-card">
          <div class="doc-card-top">
            <span class="doc-cat-tag ${d.isUserAdded ? "user" : ""}">${escHtml(d.category)}</span>
            <span class="doc-type-tag">${escHtml(d.fileType)}</span>
          </div>
          <h3>${escHtml(d.title)}</h3>
          <p class="doc-summary">${escHtml(d.summary)}</p>
          <div class="doc-meta-line">${d.pageCount || 1} sayfa · ${kbSize} KB</div>
          <div class="doc-actions">
            <button type="button" class="btn btn-teal btn-sm btn-preview" data-id="${escHtml(d.id)}" style="flex:1;">Belgeyi Aç</button>
            <button type="button" class="btn btn-outline btn-icon-sm btn-ext" data-id="${escHtml(d.id)}" title="Varsayılan PDF/belge uygulamasında aç">📁</button>
            ${d.sourceUrl ? `<button type="button" class="btn btn-outline btn-icon-sm btn-url" data-url="${escHtml(d.sourceUrl)}" title="Resmî FSMVÜ web sayfası">↗</button>` : ""}
          </div>
        </article>`;
    }).join("");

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
      box.innerHTML = `
        <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:9px;">
          <strong style="color:#004E63;">Tam Metin Eşleşmeleri (${hits.length})</strong>
          <button type="button" class="link-btn" id="askSearchedInChatBtn">Yapay Zekâya Sor →</button>
        </div>
        <div style="display:flex;flex-direction:column;gap:7px;">
          ${hits.slice(0, 7).map((h) => `
            <div style="padding:8px 10px;background:#F8FAFC;border:1px solid #E2E8F0;border-radius:9px;display:flex;justify-content:space-between;align-items:center;gap:10px;">
              <div>
                <div style="font-size:11px;font-weight:700;color:#006580;">${escHtml(h.category)} · ${escHtml(h.fileType)}${h.fileType === "PDF" ? ` · s.${h.page}` : ""}</div>
                <div style="font-weight:700;color:#02141C;">${escHtml(h.title)}</div>
                <div style="font-size:12px;color:#475569;">${escHtml(h.snippet)}</div>
              </div>
              ${h.kind === "document" ? `<button type="button" class="btn btn-teal-soft btn-sm hit-open-btn" data-id="${escHtml(h.docId)}" data-page="${h.page || 1}">Aç</button>` : ""}
            </div>`).join("")}
        </div>`;
      box.querySelector("#askSearchedInChatBtn").addEventListener("click", () => { switchTab("asistan"); sendChatMessage(q); });
      box.querySelectorAll(".hit-open-btn").forEach((b) =>
        b.addEventListener("click", () => openDocumentDrawer(b.dataset.id, Number(b.dataset.page || 1))));
    } catch { }
  }

  // =========================================================================
  // 2026-2027 Calendar (Upcoming & Active First by Default, Clean!)
  // =========================================================================
  function getTodayIso() {
    const n = new Date();
    return `${n.getFullYear()}-${String(n.getMonth() + 1).padStart(2, "0")}-${String(n.getDate()).padStart(2, "0")}`;
  }
  function daysBetween(isoA, isoB) {
    return Math.round((new Date(isoB + "T00:00:00") - new Date(isoA + "T00:00:00")) / 86400000);
  }

  function renderRailUpcomingDates() {
    const events = state.bootstrap?.calendar?.events || [];
    const today = getTodayIso();
    const upcoming = events.filter((e) => (e.end_date || e.start_date) >= today)
      .sort((a, b) => (a.start_date || "").localeCompare(b.start_date || "")).slice(0, 4);
    const list = document.getElementById("railUpcomingDates");
    list.innerHTML = upcoming.length === 0
      ? `<div class="rail-date-item">2026–2027 takvimi tamamlandı.</div>`
      : upcoming.map((ev) => {
          const diff = daysBetween(today, ev.start_date);
          return `<div class="rail-date-item" data-goto-cal="1">
            <div class="rail-date-when">${escHtml(ev.display_date)}</div>
            <div class="rail-date-title">${escHtml(ev.title)}</div>
            <div class="rail-date-rem">${diff > 0 ? `${diff} gün kaldı` : "Şu an devam ediyor"}</div>
          </div>`;
        }).join("");
    list.querySelectorAll("[data-goto-cal]").forEach((el) => el.addEventListener("click", () => switchTab("takvim")));
  }

  function renderCalendar() {
    const cal = state.bootstrap?.calendar || { events: [] };
    const today = getTodayIso();
    document.getElementById("calMetaLine").textContent = `Senato Kararı: ${cal.senate_decision || "30/07/2026-243/01"} · ${(cal.events || []).length} resmî kayıt`;

    const periods = ["Tümü", ...Array.from(new Set((cal.events || []).map((e) => e.period)))];
    const pills = document.getElementById("calPeriodPills");
    pills.innerHTML = periods.map((p) =>
      `<button type="button" class="cat-pill ${normTR(p) === normTR(state.calPeriod) ? "active" : ""}" data-period="${escHtml(p)}">${escHtml(p)}</button>`).join("");
    pills.querySelectorAll(".cat-pill").forEach((b) =>
      b.addEventListener("click", () => { state.calPeriod = b.dataset.period; renderCalendar(); }));

    const q = normTR(document.getElementById("calSearchInput").value.trim());
    const filtered = (cal.events || []).filter((e) => {
      if (state.calPeriod !== "Tümü" && normTR(e.period) !== normTR(state.calPeriod)) return false;
      const isPast = (e.end_date || e.start_date) < today;
      if (!state.calShowPast && !q && isPast) return false;
      if (!q) return true;
      return normTR(`${e.title} ${e.display_date} ${e.period}`).includes(q);
    });

    const tbody = document.getElementById("calTableBody");
    if (filtered.length === 0) {
      tbody.innerHTML = `<tr><td colspan="5" style="text-align:center;color:#64748B;padding:20px;">Eşleşen yaklaşan etkinlik yok. Tüm yıl için "Geçmiş Tarihleri Göster" seçeneğini açabilirsiniz.</td></tr>`;
      return;
    }

    tbody.innerHTML = filtered.map((ev) => {
      const diffStart = daysBetween(today, ev.start_date);
      const diffEnd = daysBetween(today, ev.end_date || ev.start_date);
      const statusHtml = diffStart > 0
        ? `<span class="cal-status-pill future">${diffStart} gün kaldı</span>`
        : (diffEnd >= 0 ? `<span class="cal-status-pill active">Devam Ediyor</span>` : `<span class="cal-status-pill past">Tamamlandı</span>`);
      return `<tr class="${ev.is_critical ? "critical" : ""}">
        <td><strong>${escHtml(ev.display_date)}</strong></td>
        <td>${escHtml(ev.title)}</td>
        <td>${escHtml(ev.period)}</td>
        <td>${statusHtml}</td>
        <td><button type="button" class="btn btn-teal-soft btn-sm btn-ics-one" data-ev-id="${escHtml(ev.id)}">.ics Kaydet</button></td>
      </tr>`;
    }).join("");

    tbody.querySelectorAll(".btn-ics-one").forEach((b) => b.addEventListener("click", () => {
      const ev = (cal.events || []).find((x) => x.id === b.dataset.evId);
      if (ev) exportIcs([ev], `FSMVU_${ev.id}.ics`);
    }));
  }

  function buildIcsString(events) {
    const fmt = (iso, add1) => {
      const d = new Date(iso + "T00:00:00");
      if (add1) d.setDate(d.getDate() + 1);
      return `${d.getFullYear()}${String(d.getMonth() + 1).padStart(2, "0")}${String(d.getDate()).padStart(2, "0")}`;
    };
    const esc = (s) => String(s || "").replace(/\\/g, "\\\\").replace(/;/g, "\\;").replace(/,/g, "\\,").replace(/\n/g, "\\n");
    const lines = ["BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//FSMVU Ogrenci Isleri//Mevzuat Asistani 2.0//TR", "CALSCALE:GREGORIAN", "X-WR-CALNAME:FSMVU 2026-2027 Akademik Takvim"];
    for (const ev of events) {
      lines.push("BEGIN:VEVENT", `UID:${ev.id}@fsmvu.edu.tr`, `DTSTART;VALUE=DATE:${fmt(ev.start_date, false)}`, `DTEND;VALUE=DATE:${fmt(ev.end_date || ev.start_date, true)}`, `SUMMARY:${esc(ev.title)}`, `DESCRIPTION:${esc(ev.period)}`, "END:VEVENT");
    }
    lines.push("END:VCALENDAR");
    return lines.join("\r\n");
  }

  async function exportIcs(events, fileName) {
    const res = await callHost("saveIcsFile", { content: buildIcsString(events), fileName });
    if (res && !res.cancelled && res.ok) showToast(`Takvim kaydedildi: ${fileName}`);
  }

  // =========================================================================
  // NotebookLM Prompts & User Docs
  // =========================================================================
  function renderNotebookPrompts() {
    const list = STARTER_PROMPTS[state.nbAudience] || STARTER_PROMPTS.personel;
    const grid = document.getElementById("nbPromptGrid");
    grid.innerHTML = list.map((q) => `<button type="button" class="nb-prompt-btn">${escHtml(q)}</button>`).join("");
    grid.querySelectorAll(".nb-prompt-btn").forEach((btn) =>
      btn.addEventListener("click", async () => {
        await callHost("copyText", { text: btn.textContent });
        showToast("Soru kopyalandı! NotebookLM'e Ctrl+V ile yapıştırabilirsiniz.");
      }));
  }

  function renderUserDocsList() {
    const userDocs = (state.bootstrap?.documents || []).filter((d) => d.isUserAdded);
    document.getElementById("userDocsCount").textContent = userDocs.length;
    const list = document.getElementById("userDocsList");
    if (userDocs.length === 0) {
      list.innerHTML = `<div class="field-hint">Henüz sonradan eklenmiş belge yok.</div>`;
      return;
    }
    list.innerHTML = userDocs.map((d) => `
      <div class="user-doc-row">
        <div>
          <div class="user-doc-title">${escHtml(d.title)}</div>
          <div class="user-doc-meta">${escHtml(d.category)} · ${escHtml(d.fileType)} · ${d.pageCount} sayfa</div>
        </div>
        <div class="btn-group-wrap">
          <button type="button" class="btn btn-teal-soft btn-sm udoc-open" data-id="${escHtml(d.id)}">Aç</button>
          <button type="button" class="btn btn-outline btn-sm udoc-del" data-id="${escHtml(d.id)}">Sil</button>
        </div>
      </div>`).join("");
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
  // Two-Way KVKK Masking + Local RAM Vault Restore
  // =========================================================================
  function maskPersonalData(text, mode = "labeled") {
    let out = String(text || "");
    const counts = { tc: 0, phone: 0, email: 0, studentNo: 0, name: 0, iban: 0 };
    const useTag = mode === "labeled";

    const storeAndToken = (val, tag) => {
      const clean = val.trim();
      if (clean) state.kvkkVault[tag] = clean;
      return useTag ? tag : "XXXXX";
    };

    out = out.replace(/\bTR\d{2}[\s-]?(?:\d{4}[\s-]?){5}\d{2}\b/gi, (m) => { counts.iban++; return storeAndToken(m, "[IBAN]"); });
    out = out.replace(/[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}/g, (m) => { counts.email++; return storeAndToken(m, "[EPOSTA]"); });
    out = out.replace(/(?<!\d)[1-9]\d{10}(?!\d)/g, (m) => { counts.tc++; return storeAndToken(m, "[TC_KIMLIK]"); });
    out = out.replace(/(?<!\d)(?:\+90|0090|0)[\s.-]?\(?5\d{2}\)?[\s.-]?\d{3}[\s.-]?\d{2}[\s.-]?\d{2}(?!\d)/g, (m) => { counts.phone++; return storeAndToken(m, "[TELEFON]"); });
    out = out.replace(/(?<!\d)5\d{2}[\s.-]\d{3}[\s.-]\d{2}[\s.-]\d{2}(?!\d)/g, (m) => { counts.phone++; return storeAndToken(m, "[TELEFON]"); });
    out = out.replace(/(?<!\d)(?:19|20|21|22|23|24|25|26|27)\d{6,8}(?!\d)/g, (m) => { counts.studentNo++; return storeAndToken(m, "[OGRENCI_NO]"); });
    out = out.replace(/((?:Ad[ıi]\s*Soyad[ıi]|Ad\s*Soyad|Öğrenci\s*Ad[ıi]|İsim\s*Soyisim)\s*[:\-]\s*)([A-ZÇĞİÖŞÜa-zçğıöşü]+(?:\s+[A-ZÇĞİÖŞÜa-zçğıöşü]+){1,3})/gi,
      (_, label, val) => { counts.name++; return `${label}${storeAndToken(val, "[AD_SOYAD]")}`; });

    renderKvkkVaultFields();
    return { masked: out, counts };
  }

  function renderKvkkVaultFields() {
    const grid = document.getElementById("kvkkVaultFields");
    if (!grid) return;
    const keys = [
      ["[AD_SOYAD]", "Ad Soyad"],
      ["[OGRENCI_NO]", "Öğrenci No"],
      ["[TC_KIMLIK]", "T.C. Kimlik No"],
      ["[TELEFON]", "Telefon"],
      ["[EPOSTA]", "E-Posta"],
      ["[IBAN]", "IBAN"]
    ];
    grid.innerHTML = keys.map(([tag, lbl]) => `
      <div>
        <label class="form-label" style="font-size:11px;">${lbl} <code>${tag}</code></label>
        <input type="text" class="input-field input-sm vault-input" data-tag="${tag}" value="${escHtml(state.kvkkVault[tag] || "")}" placeholder="${lbl} girin..." />
      </div>`).join("");
    grid.querySelectorAll(".vault-input").forEach((inp) =>
      inp.addEventListener("input", () => { state.kvkkVault[inp.dataset.tag] = inp.value; }));
  }

  function restoreFromVault(text) {
    let out = String(text || "");
    for (const [tag, val] of Object.entries(state.kvkkVault)) {
      if (val && val.trim()) out = out.split(tag).join(val.trim());
    }
    if (state.kvkkVault["[AD_SOYAD]"]) {
      out = out.replace(/\bXXXXX\b/, state.kvkkVault["[AD_SOYAD]"]);
    }
    return out;
  }

  function applyLocalKvkkRestore() {
    const masked = document.getElementById("kvkkMaskedReplyInput").value;
    document.getElementById("kvkkRestoredOutput").value = restoreFromVault(masked);
  }

  // =========================================================================
  // Settings Helpers
  // =========================================================================
  function syncProviderFormFields() {
    const provider = document.getElementById("setAiProvider").value;
    const cfg = state.bootstrap?.settings || {};
    const panel = document.getElementById("apiKeySection");
    const geminiRow = document.getElementById("geminiModelPresetRow");
    const customRow = document.getElementById("customModelRow");
    const ollamaRow = document.getElementById("ollamaUrlRow");
    const keyRow = document.getElementById("apiKeyInputRow");
    const modelInput = document.getElementById("setModelInput");
    const presetSel = document.getElementById("setGeminiPreset");

    if (provider === "local") { panel.style.display = "none"; return; }
    panel.style.display = "block";
    ollamaRow.style.display = provider === "ollama" ? "block" : "none";
    keyRow.style.display = provider === "ollama" ? "none" : "block";

    if (provider === "gemini") {
      geminiRow.style.display = "block";
      const cur = cfg.geminiModel || "gemini-3.5-flash-lite";
      if (GEMINI_PRESETS.has(cur)) {
        presetSel.value = cur;
        customRow.style.display = "none";
        modelInput.value = cur;
      } else {
        presetSel.value = "__custom__";
        customRow.style.display = "block";
        modelInput.value = cur;
      }
    } else {
      geminiRow.style.display = "none";
      customRow.style.display = "block";
      if (provider === "groq") modelInput.value = cfg.groqModel || "openai/gpt-oss-120b";
      else if (provider === "openrouter") modelInput.value = cfg.openRouterModel || "google/gemma-3-27b-it:free";
      else if (provider === "ollama") modelInput.value = cfg.ollamaModel || "gemma2:9b";
    }
  }

  function getSelectedModelValue() {
    const provider = document.getElementById("setAiProvider").value;
    if (provider === "gemini") {
      const p = document.getElementById("setGeminiPreset").value;
      return p === "__custom__" ? document.getElementById("setModelInput").value.trim() : p;
    }
    return document.getElementById("setModelInput").value.trim();
  }

  function autoResizeTextarea(el) {
    el.style.height = "auto";
    el.style.height = Math.min(el.scrollHeight, 120) + "px";
  }

  // =========================================================================
  // Event Binding
  // =========================================================================
  function bindEvents() {
    document.querySelectorAll(".side-nav-btn").forEach((b) => b.addEventListener("click", () => switchTab(b.dataset.tab)));
    document.querySelectorAll("[data-goto]").forEach((b) => b.addEventListener("click", () => switchTab(b.dataset.goto)));
    document.getElementById("sidebarEngineCard").addEventListener("click", () => switchTab("ayarlar"));

    // Sidebar Quick Sessions
    document.getElementById("sideOpenCorpNbBtn").addEventListener("click", async () => {
      const r = await callHost("openNotebook", { profile: "corporate" });
      showToast(r.message || "Kurumsal NotebookLM açıldı.");
      applyBootstrap(await callHost("bootstrap"));
    });
    document.getElementById("sideOpenFsmMailBtn").addEventListener("click", async () => {
      const r = await callHost("openNotebook", { profile: "mail" });
      showToast(r.message || "FSMVÜ Kurumsal E-Posta açıldı.");
    });

    // Topbar
    document.getElementById("topNewChatBtn").addEventListener("click", () => { switchTab("asistan"); resetChat(); });
    document.getElementById("chatHistorySelect").addEventListener("change", (e) => {
      if (e.target.value) { switchTab("asistan"); restoreSessionById(e.target.value); }
    });
    document.getElementById("topQuickSearch").addEventListener("keydown", (e) => {
      if (e.key === "Enter" && e.target.value.trim()) {
        const val = e.target.value.trim();
        switchTab("kutuphane");
        document.getElementById("libSearchInput").value = val;
        renderLibrary();
        runFullTextLibrarySearch(val);
      }
    });

    // Chat Starters & Form
    document.querySelectorAll(".starter-tab:not(.nb-aud-tab)").forEach((t) =>
      t.addEventListener("click", () => {
        state.audience = t.dataset.audience;
        document.querySelectorAll(".starter-tab:not(.nb-aud-tab)").forEach((x) => x.classList.toggle("active", x === t));
        renderStarterPrompts();
      }));

    const chatInput = document.getElementById("chatInput");
    chatInput.addEventListener("input", () => autoResizeTextarea(chatInput));
    chatInput.addEventListener("keydown", (e) => {
      if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); sendChatMessage(chatInput.value); }
    });
    // Ctrl+V Screenshot Paste into Chat!
    chatInput.addEventListener("paste", async (e) => {
      const items = e.clipboardData?.items || [];
      for (const item of items) {
        if (item.type.startsWith("image/")) {
          e.preventDefault();
          const blob = item.getAsFile();
          if (blob) {
            const url = await readBlobAsDataUrl(blob);
            openRedactModalFromDataUrl(url, blob.type);
          }
          return;
        }
      }
    });
    document.getElementById("chatForm").addEventListener("submit", (e) => { e.preventDefault(); sendChatMessage(chatInput.value); });

    // Image Attach & Redaction Canvas Events
    document.getElementById("attachImgBtn").addEventListener("click", () => document.getElementById("attachImgInput").click());
    document.getElementById("attachImgInput").addEventListener("change", async (e) => {
      const file = e.target.files?.[0];
      if (file) openRedactModalFromDataUrl(await readBlobAsDataUrl(file), file.type);
    });
    document.getElementById("removeAttachedImgBtn").addEventListener("click", clearAttachedImage);
    document.getElementById("editAttachedRedactBtn").addEventListener("click", () => {
      if (state.attachedImage) openRedactModalFromDataUrl(state.attachedImage.dataUrl, state.attachedImage.mimeType);
    });

    const canvas = document.getElementById("redactCanvas");
    const getCanvasPos = (ev) => {
      const rect = canvas.getBoundingClientRect();
      return { x: (ev.clientX - rect.left) * (canvas.width / rect.width), y: (ev.clientY - rect.top) * (canvas.height / rect.height) };
    };
    canvas.addEventListener("mousedown", (e) => {
      const p = getCanvasPos(e);
      redactState.drawing = true; redactState.startX = p.x; redactState.startY = p.y;
    });
    canvas.addEventListener("mousemove", (e) => {
      if (!redactState.drawing) return;
      const p = getCanvasPos(e);
      redrawRedactCanvas({ x: Math.min(redactState.startX, p.x), y: Math.min(redactState.startY, p.y), w: Math.abs(p.x - redactState.startX), h: Math.abs(p.y - redactState.startY) });
    });
    canvas.addEventListener("mouseup", (e) => {
      if (!redactState.drawing) return;
      redactState.drawing = false;
      const p = getCanvasPos(e);
      const box = { x: Math.min(redactState.startX, p.x), y: Math.min(redactState.startY, p.y), w: Math.abs(p.x - redactState.startX), h: Math.abs(p.y - redactState.startY) };
      if (box.w > 4 && box.h > 4) redactState.boxes.push(box);
      redrawRedactCanvas();
    });
    document.getElementById("redactUndoBtn").addEventListener("click", () => { redactState.boxes.pop(); redrawRedactCanvas(); });
    document.getElementById("redactCancelBtn").addEventListener("click", () => document.getElementById("redactModalBackdrop").classList.remove("open"));
    document.getElementById("redactConfirmBtn").addEventListener("click", () => {
      redrawRedactCanvas();
      setAttachedImage(canvas.toDataURL("image/png"), "image/png", redactState.boxes.length);
      document.getElementById("redactModalBackdrop").classList.remove("open");
    });

    // Quota Strip Links
    document.getElementById("quotaRealLinkBtn").addEventListener("click", () => callHost("openUrl", { url: "https://aistudio.google.com/rate-limit" }));
    document.getElementById("quotaConnectApiBtn").addEventListener("click", () => switchTab("ayarlar"));
    document.getElementById("composerOpenNbBtn").addEventListener("click", () => callHost("openNotebook", { profile: "corporate" }));
    document.getElementById("railDownloadIcsBtn").addEventListener("click", () => exportIcs(state.bootstrap?.calendar?.events || [], "FSMVU_Akademik_Takvim_2026_2027.ics"));

    // E-Posta Merkezi
    document.getElementById("mailToggleSetupBtn").addEventListener("click", () => {
      const d = document.getElementById("mailSetupDrawer");
      d.style.display = d.style.display === "none" ? "block" : "none";
    });
    document.getElementById("mailOpenWebBtn").addEventListener("click", async () => {
      const r = await callHost("openNotebook", { profile: "mail" });
      showToast(r.message || "FSMVÜ Mail açıldı.");
    });
    document.getElementById("mailAppPassHelpBtn").addEventListener("click", () => callHost("openUrl", { url: "https://myaccount.google.com/apppasswords" }));
    document.getElementById("mailTestConnBtn").addEventListener("click", async () => {
      document.getElementById("mailSetupStatus").textContent = "Bağlantı test ediliyor...";
      const r = await callHost("testMailConnection", {
        mailAddress: document.getElementById("mailAddrInput").value.trim(),
        newMailPassword: document.getElementById("mailPassInput").value.trim()
      });
      document.getElementById("mailSetupStatus").textContent = r.message;
      showToast(r.message);
    });
    document.getElementById("mailSaveConnBtn").addEventListener("click", async () => {
      const res = await callHost("saveSettings", {
        mailAddress: document.getElementById("mailAddrInput").value.trim(),
        newMailPassword: document.getElementById("mailPassInput").value.trim()
      });
      if (res.ok && res.bootstrap) {
        applyBootstrap(res.bootstrap);
        document.getElementById("mailPassInput").value = "";
        showToast("E-posta ayarları DPAPI ile şifreli kaydedildi. Gelen kutusu getiriliyor...");
        document.getElementById("mailRefreshBtn").click();
      }
    });
    document.getElementById("mailRefreshBtn").addEventListener("click", async () => {
      showToast("Gelen kutusu çekiliyor ve kategorileniyor...");
      const res = await callHost("fetchInbox", { limit: 30 });
      if (res.ok) {
        state.emails = res.messages || [];
        state.mailCategory = "Tümü";
        renderEmailList();
        showToast(res.message);
      } else {
        document.getElementById("mailSetupDrawer").style.display = "block";
        showToast(res.message || "Gelen kutusu alınamadı.");
      }
    });
    document.getElementById("mailQuickManualBtn").addEventListener("click", () => {
      const pane = document.getElementById("mailDetailPane");
      pane.innerHTML = `
        <div class="card-box">
          <h3 class="card-box-title">📝 Gelen E-Posta / Mesaj Metninden Anında Yanıt Üret</h3>
          <div class="form-row"><label class="form-label">Konu</label><input type="text" id="manSubj" class="input-field" placeholder="Örn: Bütünleme sınavı başvurusu" /></div>
          <div class="form-row"><label class="form-label">Gelen Metin (Otomatik KVKK Gizlenir)</label><textarea id="manBody" class="kvkk-textarea" style="min-height:150px;" placeholder="Öğrenciden gelen e-posta veya mesajı yapıştırın..."></textarea></div>
          <button type="button" class="btn btn-red" id="manGenBtn">🤖 Analiz Et &amp; Yanıt Taslağı Üret</button>
        </div>
        <div id="mailInlineDraftBox" style="margin-top:14px;"></div>`;
      pane.querySelector("#manGenBtn").addEventListener("click", () => {
        generateInlineDraftForEmail({
          subject: pane.querySelector("#manSubj").value.trim() || "FSMVÜ Öğrenci Talebi",
          bodyText: pane.querySelector("#manBody").value,
          fromName: "", fromAddress: "", messageId: ""
        });
      });
    });

    // Email Composer Modal Events
    document.getElementById("emailModalCloseBtn").addEventListener("click", () => document.getElementById("emailModalBackdrop").classList.remove("open"));
    document.getElementById("emRegenerateBtn").addEventListener("click", regenerateEmailModalDraft);
    document.getElementById("emApplyFillBtn").addEventListener("click", () => {
      const n = document.getElementById("emFillName").value.trim();
      const no = document.getElementById("emFillNo").value.trim();
      if (n) state.kvkkVault["[AD_SOYAD]"] = n;
      if (no) state.kvkkVault["[OGRENCI_NO]"] = no;
      document.getElementById("emBodyInput").value = restoreFromVault(document.getElementById("emBodyInput").value);
      showToast("Gerçek bilgiler yerel olarak taslağa yerleştirildi.");
    });
    document.getElementById("emCopyAllBtn").addEventListener("click", async () => {
      const full = `Konu: ${document.getElementById("emSubjectInput").value}\n\n${document.getElementById("emBodyInput").value}`;
      await callHost("copyText", { text: full });
      showToast("E-posta taslağı kopyalandı.");
    });
    document.getElementById("emOpenMailtoBtn").addEventListener("click", () => {
      const to = encodeURIComponent(document.getElementById("emToInput").value.trim());
      const subj = encodeURIComponent(document.getElementById("emSubjectInput").value.trim());
      const body = encodeURIComponent(document.getElementById("emBodyInput").value);
      callHost("openUrl", { url: `mailto:${to}?subject=${subj}&body=${body}` });
    });
    document.getElementById("emSendSmtpBtn").addEventListener("click", async () => {
      const to = document.getElementById("emToInput").value.trim();
      const subject = document.getElementById("emSubjectInput").value.trim();
      const body = document.getElementById("emBodyInput").value;
      if (!to) { showToast("SMTP gönderimi için Alıcı E-Posta adresini girin."); return; }
      if (!window.confirm(`Bu e-postayı onaylayıp göndermek istiyor musunuz?\n\nAlıcı: ${to}\nKonu: ${subject}`)) return;
      const res = await callHost("sendApprovedEmail", { to, subject, body });
      showToast(res.message || (res.ok ? "Gönderildi." : "Gönderilemedi."));
      if (res.ok) document.getElementById("emailModalBackdrop").classList.remove("open");
    });

    // Announcements View
    document.getElementById("annSearchInput").addEventListener("input", renderAnnouncements);
    document.getElementById("annOpenWebBtn").addEventListener("click", () => callHost("openUrl", { url: "https://ogrenci.fsm.edu.tr/Tum-Duyuru-Arsivi" }));
    document.getElementById("annSyncNowBtn").addEventListener("click", async () => {
      showToast("ogrenci.fsm.edu.tr ve fsm.edu.tr duyuruları taranıyor...");
      const res = await callHost("syncAnnouncements");
      if (res.bootstrap) applyBootstrap(res.bootstrap);
      showToast(res.message || "Duyurular güncellendi.");
    });

    // Library & Calendar
    let libTimer = null;
    document.getElementById("libSearchInput").addEventListener("input", (e) => {
      renderLibrary();
      clearTimeout(libTimer);
      libTimer = setTimeout(() => runFullTextLibrarySearch(e.target.value), 220);
    });
    document.getElementById("libAddFilesBtn").addEventListener("click", () => switchTab("kaynaklar"));
    document.getElementById("libOpenFolderBtn").addEventListener("click", () => callHost("openDataFolder", { which: "sources" }));

    document.getElementById("calSearchInput").addEventListener("input", renderCalendar);
    document.getElementById("calShowPastToggle").addEventListener("change", (e) => { state.calShowPast = e.target.checked; renderCalendar(); });
    document.getElementById("calExportAllIcsBtn").addEventListener("click", () => exportIcs(state.bootstrap?.calendar?.events || [], "FSMVU_Akademik_Takvim_2026_2027.ics"));
    document.getElementById("calOpenOfficialBtn").addEventListener("click", () => callHost("openUrl", { url: state.bootstrap?.calendar?.source_url || "https://ogrenci.fsm.edu.tr/" }));

    // NotebookLM
    document.querySelectorAll(".nb-aud-tab").forEach((t) =>
      t.addEventListener("click", () => {
        state.nbAudience = t.dataset.nbAud;
        document.querySelectorAll(".nb-aud-tab").forEach((x) => x.classList.toggle("active", x === t));
        renderNotebookPrompts();
      }));
    document.getElementById("nbLaunchCorpBtn").addEventListener("click", async () => {
      const r = await callHost("openNotebook", { profile: "corporate" });
      showToast(r.message); applyBootstrap(await callHost("bootstrap"));
    });
    document.getElementById("nbLaunchPersBtn").addEventListener("click", async () => {
      const r = await callHost("openNotebook", { profile: "personal" });
      showToast(r.message); applyBootstrap(await callHost("bootstrap"));
    });
    document.getElementById("nbResetCorpBtn").addEventListener("click", async () => {
      const r = await callHost("resetNotebookProfile", { profile: "corporate" });
      showToast(r.message); updateProfileBadge("nbCorpStatus", r.corporateProfileActive);
    });
    document.getElementById("nbResetPersBtn").addEventListener("click", async () => {
      const r = await callHost("resetNotebookProfile", { profile: "personal" });
      showToast(r.message); updateProfileBadge("nbPersStatus", r.personalProfileActive);
    });
    document.getElementById("nbUrlQuickSaveBtn").addEventListener("click", async () => {
      const res = await callHost("saveSettings", { notebookUrl: document.getElementById("nbUrlQuickInput").value.trim() });
      if (res.ok && res.bootstrap) { applyBootstrap(res.bootstrap); showToast("Bağlantı kaydedildi."); }
    });
    document.getElementById("nbOpenDefaultBrowserBtn").addEventListener("click", () => callHost("openNotebookDefaultBrowser", { url: document.getElementById("nbUrlQuickInput").value.trim() }));
    document.getElementById("nbOpenReadyFolderBtn").addEventListener("click", () => callHost("openDataFolder", { which: "notebook_ready" }));

    // Sources Import + Drag & Drop
    const dz = document.getElementById("fileDropZone");
    dz.addEventListener("click", () => document.getElementById("srcImportFilesBtn").click());
    dz.addEventListener("dragover", (e) => { e.preventDefault(); dz.classList.add("dragover"); });
    dz.addEventListener("dragleave", () => dz.classList.remove("dragover"));
    dz.addEventListener("drop", async (e) => {
      e.preventDefault(); dz.classList.remove("dragover");
      const files = Array.from(e.dataTransfer?.files || []);
      if (files.length === 0) return;
      showToast(`${files.length} dosya taranıyor...`);
      const payloadFiles = [];
      for (const f of files) {
        const dataUrl = await readBlobAsDataUrl(f);
        payloadFiles.push({ name: f.name, base64: dataUrl.split(",")[1] || "" });
      }
      const res = await callHost("importDroppedFiles", { category: document.getElementById("importCategoryInput").value.trim(), files: payloadFiles });
      if (res.bootstrap) applyBootstrap(res.bootstrap);
      if (res.result) showImportFeedback(res.result);
    });
    document.getElementById("srcImportFilesBtn").addEventListener("click", async () => {
      const res = await callHost("importFilesDialog", { category: document.getElementById("importCategoryInput").value.trim() });
      if (!res.cancelled && res.result) { if (res.bootstrap) applyBootstrap(res.bootstrap); showImportFeedback(res.result); }
    });
    document.getElementById("srcImportFolderBtn").addEventListener("click", async () => {
      const res = await callHost("importFolderDialog", { category: document.getElementById("importCategoryInput").value.trim() });
      if (!res.cancelled && res.result) { if (res.bootstrap) applyBootstrap(res.bootstrap); showImportFeedback(res.result); }
    });
    document.getElementById("srcImportUrlBtn").addEventListener("click", async () => {
      const url = document.getElementById("importUrlInput").value.trim();
      if (!url) { showToast("Geçerli bir URL girin."); return; }
      showToast("İndiriliyor ve taranıyor...");
      const res = await callHost("importFromUrl", { url, category: document.getElementById("importCategoryInput").value.trim() });
      if (res.bootstrap) applyBootstrap(res.bootstrap);
      if (res.result) showImportFeedback(res.result);
    });
    document.getElementById("srcExportZipBtn").addEventListener("click", async () => {
      const r = await callHost("exportUserZip"); if (!r.cancelled && r.ok) showToast("Kaynak paketi dışa aktarıldı.");
    });
    document.getElementById("srcImportZipBtn").addEventListener("click", async () => {
      const r = await callHost("importZipDialog");
      if (!r.cancelled && r.result) { if (r.bootstrap) applyBootstrap(r.bootstrap); showImportFeedback(r.result); }
    });
    document.getElementById("srcOpenUserDirBtn").addEventListener("click", () => callHost("openDataFolder", { which: "user" }));

    // KVKK Two-Way
    document.getElementById("kvkkDemoBtn").addEventListener("click", () => {
      document.getElementById("kvkkInput").value =
        "Ad Soyad: Ahmet Yılmaz\nT.C. Kimlik No: 12345678902\nÖğrenci No: 2024123456\nTelefon: 0532 555 44 33\nE-posta: ahmet.yilmaz@stu.fsm.edu.tr\nTalep: Sağlık raporum nedeniyle Bahar yarıyılında kayıt dondurmak istiyorum.";
      document.getElementById("kvkkMaskBtn").click();
    });
    document.getElementById("kvkkClearBtn").addEventListener("click", () => {
      document.getElementById("kvkkInput").value = "";
      document.getElementById("kvkkOutput").value = "";
    });
    document.getElementById("kvkkMaskBtn").addEventListener("click", () => {
      const mode = document.getElementById("kvkkModeSelect").value;
      const { masked, counts } = maskPersonalData(document.getElementById("kvkkInput").value, mode);
      document.getElementById("kvkkOutput").value = masked;
      const total = Object.values(counts).reduce((a, b) => a + b, 0);
      document.getElementById("kvkkStats").textContent =
        `✅ ${total} kişisel veri yerel olarak gizlendi ve geri doldurma kasasına alındı.`;
    });
    document.getElementById("kvkkCopyBtn").addEventListener("click", async () => {
      await callHost("copyText", { text: document.getElementById("kvkkOutput").value });
      showToast("Maskelenmiş metin kopyalandı.");
    });
    document.getElementById("kvkkAskAiBtn").addEventListener("click", () => {
      const val = document.getElementById("kvkkOutput").value.trim();
      if (!val) { showToast("Önce metni gizleyin."); return; }
      switchTab("asistan");
      sendChatMessage(val);
    });
    document.getElementById("kvkkClearVaultBtn").addEventListener("click", () => {
      state.kvkkVault = {}; renderKvkkVaultFields(); showToast("Yerel kasa temizlendi.");
    });
    document.getElementById("kvkkRestoreBtn").addEventListener("click", () => {
      applyLocalKvkkRestore(); showToast("Gerçek bilgiler yerel olarak yerleştirildi.");
    });
    document.getElementById("kvkkCopyRestoredBtn").addEventListener("click", async () => {
      await callHost("copyText", { text: document.getElementById("kvkkRestoredOutput").value });
      showToast("Doldurulmuş son metin kopyalandı.");
    });

    // Settings
    document.getElementById("setAiProvider").addEventListener("change", syncProviderFormFields);
    document.getElementById("setGeminiPreset").addEventListener("change", (e) => {
      const customRow = document.getElementById("customModelRow");
      if (e.target.value === "__custom__") customRow.style.display = "block";
      else { customRow.style.display = "none"; document.getElementById("setModelInput").value = e.target.value; }
    });
    document.getElementById("openAiStudioBtn").addEventListener("click", () => callHost("openUrl", { url: "https://aistudio.google.com/apikey" }));
    document.getElementById("clearApiKeyBtn").addEventListener("click", async () => {
      const res = await callHost("saveSettings", { clearApiKey: true, aiProvider: "local" });
      if (res.bootstrap) applyBootstrap(res.bootstrap);
      showToast("API anahtarı silindi.");
    });
    document.getElementById("testAiBtn").addEventListener("click", async () => {
      const box = document.getElementById("aiTestResult");
      box.style.display = "block"; box.className = "test-status-box"; box.textContent = "Test ediliyor...";
      const r = await callHost("testAiConnection", {
        aiProvider: document.getElementById("setAiProvider").value,
        newApiKey: document.getElementById("setApiKeyInput").value.trim(),
        model: getSelectedModelValue(),
        ollamaUrl: document.getElementById("setOllamaUrl").value.trim()
      });
      box.className = `test-status-box ${r.ok ? "ok" : "err"}`;
      box.textContent = r.message;
    });
    document.getElementById("saveSettingsBtn").addEventListener("click", async () => {
      const provider = document.getElementById("setAiProvider").value;
      const modelVal = getSelectedModelValue();
      const payload = {
        aiProvider: provider,
        ollamaUrl: document.getElementById("setOllamaUrl").value.trim(),
        notebookUrl: document.getElementById("setNotebookUrl").value.trim(),
        corporateAccountHint: document.getElementById("setCorpAccount").value.trim(),
        mailSignature: document.getElementById("setMailSignature").value,
        autoSyncAnnouncements: document.getElementById("setAutoSyncAnn").checked,
        autoCheckUpdates: document.getElementById("setAutoCheckUpdates").checked,
        githubRepo: document.getElementById("setGithubRepo").value.trim(),
        minimizeToTrayOnClose: document.getElementById("setMinimizeToTray").checked
      };
      if (provider === "gemini") payload.geminiModel = modelVal;
      else if (provider === "groq") payload.groqModel = modelVal;
      else if (provider === "openrouter") payload.openRouterModel = modelVal;
      else if (provider === "ollama") payload.ollamaModel = modelVal;

      const rawKey = document.getElementById("setApiKeyInput").value.trim();
      if (rawKey) payload.newApiKey = rawKey;

      const res = await callHost("saveSettings", payload);
      if (res.ok && res.bootstrap) { applyBootstrap(res.bootstrap); showToast("Ayarlar kaydedildi."); }
    });

    // Auto-Update Banner & Manual Check
    document.getElementById("updateDismissBtn").addEventListener("click", () => {
      document.getElementById("updateBanner").style.display = "none";
    });
    document.getElementById("updateReleasePageBtn").addEventListener("click", () => {
      if (state.availableUpdate?.releasePageUrl) callHost("openUrl", { url: state.availableUpdate.releasePageUrl });
    });
    document.getElementById("updateInstallNowBtn").addEventListener("click", async () => {
      if (!state.availableUpdate?.downloadUrl) {
        if (state.availableUpdate?.releasePageUrl) callHost("openUrl", { url: state.availableUpdate.releasePageUrl });
        return;
      }
      const btn = document.getElementById("updateInstallNowBtn");
      btn.disabled = true;
      btn.textContent = "İndiriliyor...";
      const res = await callHost("installUpdate", {
        downloadUrl: state.availableUpdate.downloadUrl,
        sha256: state.availableUpdate.sha256 || ""
      });
      if (!res.ok) {
        btn.disabled = false;
        btn.textContent = "⬇️ Şimdi Güncelle";
        document.getElementById("updateProgressWrap").style.display = "none";
        showToast(res.message || "Güncelleme indirilemedi.");
      }
    });
    document.getElementById("checkUpdatesNowBtn").addEventListener("click", async () => {
      const statusEl = document.getElementById("updateCheckStatusText");
      statusEl.textContent = "GitHub kontrol ediliyor...";
      const res = await callHost("checkForUpdates");
      statusEl.textContent = res.message || "Kontrol tamamlandı.";
      showToast(res.message || "Kontrol tamamlandı.");
      if (res.checkedOk && res.hasUpdate) showUpdateBanner(res);
    });

    // Drawer
    document.getElementById("drawerCloseBtn").addEventListener("click", closeDocumentDrawer);
    document.getElementById("docDrawerBackdrop").addEventListener("click", (e) => { if (e.target.id === "docDrawerBackdrop") closeDocumentDrawer(); });
    document.getElementById("drawerOpenExternalBtn").addEventListener("click", () => { if (state.activeDrawerDoc) callHost("openDocumentExternal", { docId: state.activeDrawerDoc.id }); });
    document.getElementById("drawerOpenUrlBtn").addEventListener("click", () => { if (state.activeDrawerDoc?.sourceUrl) callHost("openUrl", { url: state.activeDrawerDoc.sourceUrl }); });
  }

  document.addEventListener("DOMContentLoaded", async () => {
    bindEvents();
    loadChatSessions();
    try {
      applyBootstrap(await callHost("bootstrap"));
    } catch (err) {
      showToast(`Başlatma uyarısı: ${err.message}`);
    }
  });
})();
