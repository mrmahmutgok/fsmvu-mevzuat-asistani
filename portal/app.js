/* ==========================================================================
   FSMVÜ Öğrenci İşleri Direktörlüğü — Mevzuat & Prosedür Bilgi Portalı
   Zero-dependency, 100% offline-compatible interactive client logic.
   Zero external tracking, zero personal data transmission (KVKK safe).
   ========================================================================== */
(() => {
  "use strict";

  const DATA = window.FSMVU_PORTAL_DATA || {
    generated_at: "-",
    stats: {},
    calendar: { events: [] },
    documents: [],
    faqs: [],
    system_prompt: "",
  };

  const DEFAULT_NOTEBOOK_URL = "https://notebooklm.google.com/";
  const STORAGE_KEY_NOTEBOOK = "fsmvu_oidb_notebooklm_url_v1";

  // 12 ready sample questions (6 Personel + 6 Öğrenci)
  const SAMPLE_PROMPTS = {
    personel: [
      {
        tag: "Azami Süre · Ek Sınav",
        text: "Azami süresi dolan bir öğrencinin 1. ve 2. ek sınav hakları, başvuru koşulları ve ek süre hesaplaması hangi esaslara göre yapılır? Dayanak belge ve maddeleriyle özetle.",
      },
      {
        tag: "Bütünleme Esasları",
        text: "Bütünleme sınavına hangi öğrenciler girebilir, bütünleme notu dönem sonu final notunun yerine geçer mi ve 2026–2027 Güz/Bahar bütünleme takvimi nedir?",
      },
      {
        tag: "Mazeretli Ders Kaydı",
        text: "Mazeretli ders kaydı başvurusu hangi haklı gerekçelerle, hangi süre içinde ve hangi form/kurul onayıyla işleme alınır?",
      },
      {
        tag: "Mezuniyet Derecesi",
        text: "Ön lisans ve lisans programlarında mezuniyet derecesine (ilk 3) girecek öğrencilerin tespitinde hangi şartlar ve istisnalar dikkate alınır?",
      },
      {
        tag: "Burs & İndirim Kuralları",
        text: "Birden fazla bursa hak kazanan öğrenci hangi burslardan birlikte yararlanabilir, disiplin cezası durumunda hangi burslar kesilir?",
      },
      {
        tag: "Kayıt Dondurma · Yatay Geçiş",
        text: "Geçici ayrılma (kayıt dondurma) en fazla kaç yarıyıl yapılabilir, azami süreden sayılır mı ve kurum içi yatay geçişte burs durumu nasıl etkilenir?",
      },
    ],
    ogrenci: [
      {
        tag: "2026–2027 Sınav Takvimi",
        text: "2026–2027 Güz ve Bahar yarıyılı final sınavları, bütünleme ders seçimi ve tek ders sınavı tarihleri nelerdir?",
      },
      {
        tag: "Çift Anadal (ÇAP) & Yandal",
        text: "Çift Anadal (ÇAP) ve Yandal programına başvurmak için kaçıncı yarıyılda olmalıyım, gereken en az AGNO, başarı sıralaması ve burs şartları nelerdir?",
      },
      {
        tag: "Devam Zorunluluğu",
        text: "FSMVÜ'de teorik ve uygulamalı derslerde devam zorunluluğu oranı nedir, sağlık raporu devamsızlıktan düşer mi?",
      },
      {
        tag: "Tek Ders Sınavı",
        text: "Mezuniyet için tek dersi kalan bir öğrenci tek ders sınavına hangi şartlarla başvurabilir ve nereye dilekçe vermelidir?",
      },
      {
        tag: "Yaz Okulu",
        text: "Yaz okulunda en fazla kaç ders/kredi alınabilir ve başka bir üniversitenin yaz okulundan ders almak için izlemem gereken adımlar nelerdir?",
      },
      {
        tag: "Diploma & Öğrenci Belgesi",
        text: "Mezuniyet işlemlerinde ilişik kesme nasıl yapılır, Diploma Eki nedir ve öğrenci belgesi / transkript nereden alınır?",
      },
    ],
  };

  // Turkish-safe normalization (İ/i/I/ı/Ş/ş/Ğ/ğ/Ü/ü/Ö/ö/Ç/ç)
  function normTR(str) {
    return String(str || "")
      .replace(/İ/g, "i")
      .replace(/I/g, "i")
      .replace(/ı/g, "i")
      .replace(/Ş/g, "s")
      .replace(/ş/g, "s")
      .replace(/Ğ/g, "g")
      .replace(/ğ/g, "g")
      .replace(/Ü/g, "u")
      .replace(/ü/g, "u")
      .replace(/Ö/g, "o")
      .replace(/ö/g, "o")
      .replace(/Ç/g, "c")
      .replace(/ç/g, "c")
      .toLowerCase();
  }

  function escapeHtml(str) {
    return String(str || "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");
  }

  // Toast helper
  let toastTimer = null;
  function showToast(msg) {
    const el = document.getElementById("toast");
    if (!el) return;
    el.textContent = msg;
    el.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.remove("show"), 3200);
  }

  // Clipboard helper (works on both http:// and file://)
  async function copyText(text, successMsg) {
    try {
      if (navigator.clipboard && window.isSecureContext) {
        await navigator.clipboard.writeText(text);
      } else {
        const ta = document.createElement("textarea");
        ta.value = text;
        ta.style.position = "fixed";
        ta.style.opacity = "0";
        document.body.appendChild(ta);
        ta.select();
        document.execCommand("copy");
        document.body.removeChild(ta);
      }
      showToast(successMsg || "Panoya kopyalandı!");
    } catch {
      showToast("Kopyalama sırasında tarayıcı izni gerekti; metni elle seçip kopyalayabilirsiniz.");
    }
  }

  // Date helpers
  function parseIsoDate(iso) {
    const [y, m, d] = String(iso).split("-").map(Number);
    return new Date(y, (m || 1) - 1, d || 1);
  }

  function getTodayLocal() {
    const now = new Date();
    return new Date(now.getFullYear(), now.getMonth(), now.getDate());
  }

  function daysBetween(a, b) {
    return Math.round((b.getTime() - a.getTime()) / 86400000);
  }

  function formatTodayTR(dateObj) {
    return dateObj.toLocaleDateString("tr-TR", {
      day: "numeric",
      month: "long",
      year: "numeric",
    });
  }

  // =========================================================================
  // 1. Navigation & Tabs
  // =========================================================================
  function switchTab(tabId) {
    document.querySelectorAll(".nav-tab").forEach((btn) => {
      btn.classList.toggle("active", btn.dataset.tab === tabId);
    });
    document.querySelectorAll(".tab-panel").forEach((panel) => {
      panel.classList.toggle("active", panel.id === `tab-${tabId}`);
    });
    const nav = document.getElementById("mainNav");
    if (nav) nav.classList.remove("open");
    const menuBtn = document.getElementById("mobileMenuBtn");
    if (menuBtn) menuBtn.setAttribute("aria-expanded", "false");
    window.scrollTo({ top: 0, behavior: "smooth" });
  }

  function initNavigation() {
    document.querySelectorAll(".nav-tab").forEach((btn) => {
      btn.addEventListener("click", () => switchTab(btn.dataset.tab));
    });
    document.querySelectorAll("[data-goto-tab]").forEach((btn) => {
      btn.addEventListener("click", () => switchTab(btn.dataset.gotoTab));
    });
    const brandLink = document.getElementById("brandHomeLink");
    if (brandLink) {
      brandLink.addEventListener("click", (e) => {
        e.preventDefault();
        switchTab("genel");
      });
    }
    const mobileBtn = document.getElementById("mobileMenuBtn");
    const mainNav = document.getElementById("mainNav");
    if (mobileBtn && mainNav) {
      mobileBtn.addEventListener("click", () => {
        const isOpen = mainNav.classList.toggle("open");
        mobileBtn.setAttribute("aria-expanded", String(isOpen));
      });
    }
  }

  // =========================================================================
  // 2. Hero Stats & Quick Category Cards
  // =========================================================================
  function renderHeroStats() {
    const s = DATA.stats || {};
    const set = (id, val) => {
      const el = document.getElementById(id);
      if (el) el.textContent = val;
    };
    set("statPdfCount", `${s.pdf_count || 0}`);
    set("statMdCount", `${s.md_count || 0}`);
    set("statCalCount", `${s.calendar_events || 0}`);
    set("statUpdated", DATA.generated_at || "-");
    set("heroTodayLabel", formatTodayTR(getTodayLocal()));
  }

  function renderHomeQuickCards() {
    const container = document.getElementById("homeQuickCards");
    if (!container) return;
    const groups = {};
    (DATA.documents || []).forEach((doc) => {
      if (!groups[doc.category_label]) groups[doc.category_label] = [];
      groups[doc.category_label].push(doc);
    });

    const descMap = {
      "Yönetmelikler": "Ön lisans, lisans, lisansüstü, YÖK yatay geçiş/ÇAP ve UZEM/TÜMER resmî yönetmelikleri.",
      "Yönergeler": "Burs, ÇAP, Yandal, Yaz Okulu, Yatay/Dikey Geçiş, Diploma, Staj, Hazırlık ve Sosyal Transkript yönergeleri.",
      "Usul ve Esaslar": "Bütünleme, Ek Sınav/Ek Süre, Mazeretli Ders Kaydı, Mezuniyet Derecesi ve Pedagojik Formasyon esasları.",
      "İşlem Kılavuzları": "Kayıt Yenileme, Tek Ders, Mezuniyet, Kayıt Dondurma ve Özel Öğrenci resmî işlem kılavuzları.",
      "Akademik Takvim": "Senato onaylı 2026–2027 Güz, Bahar ve Yaz Okulu tüm akademik takvim tarihleri.",
      "Genel Bilgiler ve Burslar": "FSMVÜ burs oranları, yatay geçiş bilgileri, banka hesapları ve direktörlük görev tanımı.",
      "Formlar ve Dilekçeler": "KYS eğitim-öğretim formları, OBS ve e-Devlet resmî başvuru kanalları.",
      "Sıkça Sorulan Sorular": "Resmî FSMVÜ web sitesinden derlenen doğrulanmış temel sorular ve yanıtları.",
    };

    container.innerHTML = Object.entries(groups)
      .map(([cat, items]) => {
        const pdfs = items.filter((i) => i.type === "pdf").length;
        const mds = items.length - pdfs;
        return `
          <article class="doc-card">
            <div>
              <div class="doc-badges">
                <span class="badge badge-teal">${items.length} Belge</span>
                ${pdfs ? `<span class="badge badge-red">${pdfs} PDF</span>` : ""}
                ${mds ? `<span class="badge badge-eco">${mds} Bilgi/MD</span>` : ""}
              </div>
              <h3 class="doc-title" style="margin-top: 10px;">${escapeHtml(cat)}</h3>
              <p class="doc-meta" style="margin: 6px 0 0;">${escapeHtml(descMap[cat] || "Resmî FSMVÜ mevzuat ve rehber belgeleri.")}</p>
            </div>
            <div class="doc-actions">
              <button type="button" class="btn btn-primary btn-sm" data-open-cat="${escapeHtml(cat)}">
                Belgeleri Listele →
              </button>
            </div>
          </article>
        `;
      })
      .join("");

    container.querySelectorAll("[data-open-cat]").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeCategory = btn.dataset.openCat;
        renderLibraryFilters();
        renderLibraryGrid();
        switchTab("kutuphane");
      });
    });
  }

  // =========================================================================
  // 3. Gemini Not Defteri Launcher + 12 Sample Prompts
  // =========================================================================
  function getSavedNotebookUrl() {
    try {
      const saved = localStorage.getItem(STORAGE_KEY_NOTEBOOK);
      return saved && saved.startsWith("http") ? saved : DEFAULT_NOTEBOOK_URL;
    } catch {
      return DEFAULT_NOTEBOOK_URL;
    }
  }

  function initNotebookLauncher() {
    const openBtn = document.getElementById("openNotebookBtn");
    const toggleBtn = document.getElementById("toggleLinkConfigBtn");
    const configBar = document.getElementById("notebookLinkConfig");
    const urlInput = document.getElementById("notebookUrlInput");
    const saveBtn = document.getElementById("saveNotebookUrlBtn");
    const resetBtn = document.getElementById("resetNotebookUrlBtn");

    function applyUrl(u) {
      if (openBtn) openBtn.href = u;
      if (urlInput) urlInput.value = u === DEFAULT_NOTEBOOK_URL ? "" : u;
    }

    applyUrl(getSavedNotebookUrl());

    if (toggleBtn && configBar) {
      toggleBtn.addEventListener("click", () => {
        const isHidden = configBar.style.display === "none";
        configBar.style.display = isHidden ? "flex" : "none";
        if (isHidden && urlInput) urlInput.focus();
      });
    }

    if (saveBtn && urlInput) {
      saveBtn.addEventListener("click", () => {
        const val = urlInput.value.trim();
        if (!val || !/^https?:\/\//i.test(val)) {
          showToast("Lütfen https:// ile başlayan geçerli bir Gemini Not Defteri bağlantısı girin.");
          return;
        }
        try {
          localStorage.setItem(STORAGE_KEY_NOTEBOOK, val);
        } catch {
          // Ignore storage restrictions
        }
        applyUrl(val);
        configBar.style.display = "none";
        showToast("Gemini Not Defteri paylaşım linki kaydedildi!");
      });
    }

    if (resetBtn) {
      resetBtn.addEventListener("click", () => {
        try {
          localStorage.removeItem(STORAGE_KEY_NOTEBOOK);
        } catch {
          // Ignore
        }
        applyUrl(DEFAULT_NOTEBOOK_URL);
        showToast("Varsayılan notebooklm.google.com bağlantısına dönüldü.");
      });
    }

    // Audience tabs
    let activeAudience = "personel";
    function renderPrompts() {
      const grid = document.getElementById("promptGrid");
      if (!grid) return;
      const list = SAMPLE_PROMPTS[activeAudience] || [];
      grid.innerHTML = list
        .map(
          (p, i) => `
          <button type="button" class="prompt-card" data-prompt-idx="${i}">
            <div>
              <span class="prompt-tag">${escapeHtml(p.tag)}</span>
              <div class="prompt-text" style="margin-top: 10px;">${escapeHtml(p.text)}</div>
            </div>
            <div class="prompt-footer">
              <span>Soruyu Kopyala</span>
              <span>📋</span>
            </div>
          </button>
        `
        )
        .join("");

      grid.querySelectorAll(".prompt-card").forEach((card) => {
        card.addEventListener("click", () => {
          const item = list[Number(card.dataset.promptIdx)];
          if (item) {
            copyText(item.text, "Soru kopyalandı! 'Gemini Not Defterini Aç' ile yapıştırabilirsiniz.");
          }
        });
      });
    }

    document.querySelectorAll(".seg-btn").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeAudience = btn.dataset.audience;
        document.querySelectorAll(".seg-btn").forEach((b) => {
          const isAct = b === btn;
          b.classList.toggle("active", isAct);
          b.setAttribute("aria-selected", String(isAct));
        });
        renderPrompts();
      });
    });

    renderPrompts();
  }

  // =========================================================================
  // 4. Live Turkish Search (Docs + Calendar + FAQs)
  // =========================================================================
  function buildSnippet(rawText, query) {
    if (!rawText) return "";
    const normText = normTR(rawText);
    const terms = normTR(query).split(/\s+/).filter(Boolean);
    let bestPos = -1;
    for (const t of terms) {
      const idx = normText.indexOf(t);
      if (idx !== -1 && (bestPos === -1 || idx < bestPos)) {
        bestPos = idx;
      }
    }
    const start = bestPos === -1 ? 0 : Math.max(0, bestPos - 75);
    const slice = rawText.slice(start, start + 230).trim();
    let safe = escapeHtml(slice);
    // Highlight matching terms (case/diacritic tolerant via regex)
    for (const t of terms) {
      if (t.length < 2) continue;
      const pattern = t
        .replace(/[.*+?^${}()|[\]\\]/g, "\\$&")
        .replace(/i/g, "[iİIı]")
        .replace(/s/g, "[sSşŞ]")
        .replace(/g/g, "[gGğĞ]")
        .replace(/u/g, "[uUüÜ]")
        .replace(/o/g, "[oOöÖ]")
        .replace(/c/g, "[cCçÇ]");
      try {
        safe = safe.replace(new RegExp(`(${pattern})`, "gi"), "<mark>$1</mark>");
      } catch {
        // Ignore regex error
      }
    }
    return (start > 0 ? "…" : "") + safe + (start + 230 < rawText.length ? "…" : "");
  }

  function runGlobalSearch(rawQuery) {
    const wrap = document.getElementById("searchResultsWrap");
    const listEl = document.getElementById("searchResultList");
    const metaEl = document.getElementById("searchResultsMeta");
    const clearBtn = document.getElementById("clearSearchBtn");
    const query = String(rawQuery || "").trim();

    if (clearBtn) clearBtn.classList.toggle("visible", query.length > 0);
    if (!query || query.length < 2) {
      if (wrap) wrap.classList.remove("visible");
      return;
    }

    const terms = normTR(query).split(/\s+/).filter(Boolean);
    const hits = [];

    // Search documents (title + category + extracted full PDF/MD text)
    (DATA.documents || []).forEach((doc) => {
      const titleN = normTR(doc.title);
      const catN = normTR(doc.category_label);
      const bodyN = normTR(doc.search_text || "");
      let score = 0;
      let matchedAll = true;
      for (const t of terms) {
        const inTitle = titleN.includes(t);
        const inCat = catN.includes(t);
        const inBody = bodyN.includes(t);
        if (!inTitle && !inCat && !inBody) {
          matchedAll = false;
          break;
        }
        if (inTitle) score += 10;
        if (inCat) score += 4;
        if (inBody) score += 2;
      }
      if (matchedAll) {
        hits.push({
          kind: "doc",
          score,
          badge: doc.category_label,
          typeBadge: doc.type === "pdf" ? `PDF · ${doc.pages || "?"} s.` : "Bilgi / MD",
          title: doc.title,
          snippet: buildSnippet(doc.search_text || doc.title, query),
          doc,
        });
      }
    });

    // Search 2026-2027 Calendar Events
    ((DATA.calendar && DATA.calendar.events) || []).forEach((ev) => {
      const hay = normTR(`${ev.title} ${ev.display_date} ${ev.period} ${ev.category} ${ev.warning_note || ""}`);
      if (terms.every((t) => hay.includes(t))) {
        hits.push({
          kind: "calendar",
          score: 8,
          badge: "2026–2027 Takvim",
          typeBadge: ev.display_date,
          title: ev.title,
          snippet: `${escapeHtml(ev.period)} · ${escapeHtml(ev.category)}${ev.has_typo_warning ? " · ⚠️ 22–26 Şubat 2027 uyarılı kayıt" : ""}`,
          event: ev,
        });
      }
    });

    // Search FAQs
    (DATA.faqs || []).forEach((qa) => {
      const hay = normTR(`${qa.question} ${qa.answer}`);
      if (terms.every((t) => hay.includes(t))) {
        hits.push({
          kind: "faq",
          score: 7,
          badge: "Resmî S.S.S.",
          typeBadge: "Soru & Cevap",
          title: qa.question,
          snippet: buildSnippet(qa.answer, query),
          qa,
        });
      }
    });

    hits.sort((a, b) => b.score - a.score);
    const shown = hits.slice(0, 24);

    if (metaEl) {
      metaEl.textContent = `"${query}" için toplam ${hits.length} resmî kayıt bulundu${hits.length > 24 ? " (ilk 24 gösteriliyor)" : ""}.`;
    }

    if (!shown.length) {
      listEl.innerHTML = `
        <div class="search-hit" style="grid-column: 1 / -1;">
          <div class="search-hit-title">Eşleşen kayıt bulunamadı</div>
          <div class="search-hit-snippet">
            Farklı bir anahtar kelime deneyin (örn: <strong>bütünleme</strong>, <strong>ek sınav</strong>, <strong>burs</strong>, <strong>kayıt dondurma</strong>)
            veya sorunuzu doğrudan <strong>Gemini Not Defteri</strong> asistanına sorun.
          </div>
        </div>
      `;
    } else {
      listEl.innerHTML = shown
        .map((h, idx) => {
          let actionHtml = "";
          if (h.kind === "doc") {
            const openBtn =
              h.doc.type === "pdf"
                ? `<a href="${escapeHtml(h.doc.local_path)}" target="_blank" class="btn btn-primary btn-sm">PDF Aç ↗</a>`
                : `<button type="button" class="btn btn-primary btn-sm" data-read-doc-id="${escapeHtml(h.doc.id)}">Metni Oku</button>`;
            actionHtml = `
              ${openBtn}
              <a href="${escapeHtml(h.doc.source_url)}" target="_blank" rel="noopener noreferrer" class="btn btn-outline btn-sm">Resmî Link ↗</a>
            `;
          } else if (h.kind === "calendar") {
            actionHtml = `
              <button type="button" class="btn btn-primary btn-sm" data-ics-event-id="${escapeHtml(h.event.id)}">+ Takvime Ekle (.ics)</button>
              <button type="button" class="btn btn-outline btn-sm" data-goto-cal="1">Takvimde Gör</button>
            `;
          } else {
            actionHtml = `<button type="button" class="btn btn-outline btn-sm" data-read-faq-idx="${idx}">Tam Cevabı Oku</button>`;
          }

          return `
            <article class="search-hit">
              <div>
                <div class="doc-badges">
                  <span class="badge badge-teal">${escapeHtml(h.badge)}</span>
                  <span class="badge badge-slate">${escapeHtml(h.typeBadge)}</span>
                </div>
                <div class="search-hit-title">${escapeHtml(h.title)}</div>
                <div class="search-hit-snippet">${h.snippet}</div>
              </div>
              <div class="doc-actions">${actionHtml}</div>
            </article>
          `;
        })
        .join("");

      // Bind dynamic buttons in search results
      listEl.querySelectorAll("[data-read-doc-id]").forEach((btn) => {
        btn.addEventListener("click", () => openDocReader(btn.dataset.readDocId));
      });
      listEl.querySelectorAll("[data-ics-event-id]").forEach((btn) => {
        btn.addEventListener("click", () => {
          const ev = (DATA.calendar.events || []).find((e) => e.id === btn.dataset.icsEventId);
          if (ev) downloadIcs([ev], `FSMVU_${ev.id}.ics`);
        });
      });
      listEl.querySelectorAll("[data-goto-cal]").forEach((btn) => {
        btn.addEventListener("click", () => {
          wrap.classList.remove("visible");
          switchTab("takvim");
        });
      });
      listEl.querySelectorAll("[data-read-faq-idx]").forEach((btn) => {
        btn.addEventListener("click", () => {
          const hit = shown[Number(btn.dataset.readFaqIdx)];
          if (hit && hit.qa) openTextModal(hit.qa.question, hit.qa.answer);
        });
      });
    }

    if (wrap) wrap.classList.add("visible");
  }

  function initSearch() {
    const input = document.getElementById("globalSearchInput");
    const clearBtn = document.getElementById("clearSearchBtn");
    const closeBtn = document.getElementById("closeSearchResultsBtn");

    if (input) {
      input.addEventListener("input", () => runGlobalSearch(input.value));
    }
    if (clearBtn && input) {
      clearBtn.addEventListener("click", () => {
        input.value = "";
        runGlobalSearch("");
        input.focus();
      });
    }
    if (closeBtn && input) {
      closeBtn.addEventListener("click", () => {
        input.value = "";
        runGlobalSearch("");
      });
    }
    document.querySelectorAll(".chip-btn[data-search]").forEach((chip) => {
      chip.addEventListener("click", () => {
        if (!input) return;
        input.value = chip.dataset.search;
        runGlobalSearch(input.value);
        const wrap = document.getElementById("searchResultsWrap");
        if (wrap) wrap.scrollIntoView({ behavior: "smooth", block: "start" });
      });
    });
  }

  // =========================================================================
  // 5. Categorized Document Library + Modal Reader
  // =========================================================================
  let activeCategory = "ALL";
  let libraryQuery = "";

  function openTextModal(title, bodyText) {
    const modal = document.getElementById("docModal");
    const tEl = document.getElementById("docModalTitle");
    const bEl = document.getElementById("docModalBody");
    if (!modal || !tEl || !bEl) return;
    tEl.textContent = title;
    bEl.textContent = bodyText;
    modal.classList.add("open");
  }

  function openDocReader(docId) {
    const doc = (DATA.documents || []).find((d) => d.id === docId);
    if (!doc) return;
    const header = `Resmî Kaynak: ${doc.source_url}\nKategori: ${doc.category_label}\n\n${"─".repeat(52)}\n\n`;
    openTextModal(doc.title, header + (doc.search_text || "Önizleme metni bulunamadı."));
  }

  function initModal() {
    const modal = document.getElementById("docModal");
    const closeBtn = document.getElementById("docModalClose");
    if (closeBtn && modal) {
      closeBtn.addEventListener("click", () => modal.classList.remove("open"));
      modal.addEventListener("click", (e) => {
        if (e.target === modal) modal.classList.remove("open");
      });
      document.addEventListener("keydown", (e) => {
        if (e.key === "Escape") modal.classList.remove("open");
      });
    }
  }

  function renderLibraryFilters() {
    const pillsEl = document.getElementById("categoryFilterPills");
    if (!pillsEl) return;
    const counts = {};
    (DATA.documents || []).forEach((d) => {
      counts[d.category_label] = (counts[d.category_label] || 0) + 1;
    });
    const cats = ["ALL", ...Object.keys(counts)];
    pillsEl.innerHTML = cats
      .map((c) => {
        const lbl = c === "ALL" ? `Tümü (${(DATA.documents || []).length})` : `${c} (${counts[c]})`;
        return `<button type="button" class="filter-pill ${activeCategory === c ? "active" : ""}" data-cat="${escapeHtml(c)}">${escapeHtml(lbl)}</button>`;
      })
      .join("");

    pillsEl.querySelectorAll(".filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeCategory = btn.dataset.cat;
        renderLibraryFilters();
        renderLibraryGrid();
      });
    });
  }

  function renderLibraryGrid() {
    const grid = document.getElementById("libraryGrid");
    const badge = document.getElementById("libraryCountBadge");
    if (!grid) return;

    const qNorm = normTR(libraryQuery.trim());
    const filtered = (DATA.documents || []).filter((doc) => {
      if (activeCategory !== "ALL" && doc.category_label !== activeCategory) return false;
      if (qNorm) {
        const hay = normTR(`${doc.title} ${doc.category_label} ${doc.search_text || ""}`);
        return qNorm.split(/\s+/).every((t) => hay.includes(t));
      }
      return true;
    });

    if (badge) badge.textContent = `${filtered.length} / ${(DATA.documents || []).length} Resmî Belge`;

    if (!filtered.length) {
      grid.innerHTML = `<div class="card" style="grid-column: 1 / -1;">Filtreye uygun belge bulunamadı.</div>`;
      return;
    }

    grid.innerHTML = filtered
      .map((doc) => {
        const isPdf = doc.type === "pdf";
        const sizeLabel = doc.size_kb >= 1024 ? `${(doc.size_kb / 1024).toFixed(1)} MB` : `${doc.size_kb} KB`;
        const primaryAction = isPdf
          ? `<a href="${escapeHtml(doc.local_path)}" target="_blank" class="btn btn-primary btn-sm">Yerel PDF Aç ↗</a>`
          : `<button type="button" class="btn btn-primary btn-sm" data-read-doc="${escapeHtml(doc.id)}">Portalda Oku</button>`;

        return `
          <article class="doc-card">
            <div>
              <div class="doc-badges">
                <span class="badge badge-teal">${escapeHtml(doc.category_label)}</span>
                <span class="badge ${isPdf ? "badge-red" : "badge-eco"}">${isPdf ? "PDF" : "Markdown"}</span>
                ${doc.searchable ? `<span class="badge badge-eco">Aranabilir</span>` : ""}
              </div>
              <h3 class="doc-title" style="margin-top: 10px;">${escapeHtml(doc.title)}</h3>
              <div class="doc-meta" style="margin-top: 6px;">
                ${isPdf && doc.pages ? `${doc.pages} sayfa · ` : ""}${sizeLabel} · Paket: <code>${escapeHtml(doc.ready_file)}</code>
              </div>
            </div>
            <div class="doc-actions">
              ${primaryAction}
              <a href="${escapeHtml(doc.source_url)}" target="_blank" rel="noopener noreferrer" class="btn btn-outline btn-sm">Resmî Kaynak ↗</a>
            </div>
          </article>
        `;
      })
      .join("");

    grid.querySelectorAll("[data-read-doc]").forEach((btn) => {
      btn.addEventListener("click", () => openDocReader(btn.dataset.readDoc));
    });
  }

  function initLibrary() {
    renderLibraryFilters();
    renderLibraryGrid();
    const filterInput = document.getElementById("libraryFilterInput");
    if (filterInput) {
      filterInput.addEventListener("input", () => {
        libraryQuery = filterInput.value;
        renderLibraryGrid();
      });
    }
  }

  // =========================================================================
  // 6. 2026–2027 Academic Calendar, Live Countdown & .ics Generator
  // =========================================================================
  function formatIcsDate(isoDate, addDays = 0) {
    const dt = parseIsoDate(isoDate);
    if (addDays) dt.setDate(dt.getDate() + addDays);
    const y = dt.getFullYear();
    const m = String(dt.getMonth() + 1).padStart(2, "0");
    const d = String(dt.getDate()).padStart(2, "0");
    return `${y}${m}${d}`;
  }

  function escapeIcs(text) {
    return String(text || "")
      .replace(/\\/g, "\\\\")
      .replace(/;/g, "\\;")
      .replace(/,/g, "\\,")
      .replace(/\r?\n/g, "\\n");
  }

  function downloadIcs(events, filename) {
    if (!events || !events.length) {
      showToast("İndirilecek takvim kaydı bulunamadı.");
      return;
    }
    const stamp = new Date().toISOString().replace(/[-:]/g, "").replace(/\.\d{3}Z$/, "Z");
    const lines = [
      "BEGIN:VCALENDAR",
      "VERSION:2.0",
      "PRODID:-//FSMVU Ogrenci Isleri//2026-2027 Akademik Takvim//TR",
      "CALSCALE:GREGORIAN",
      "METHOD:PUBLISH",
      "X-WR-CALNAME:FSMVÜ 2026-2027 Akademik Takvim",
      "X-WR-TIMEZONE:Europe/Istanbul",
    ];

    events.forEach((ev) => {
      const desc = `${ev.period} | ${ev.category}${ev.warning_note ? "\\n" + ev.warning_note : ""}\\nKaynak: https://ogrenci.fsm.edu.tr`;
      lines.push(
        "BEGIN:VEVENT",
        `UID:fsmvu-2026-2027-${ev.id}@ogrenci.fsm.edu.tr`,
        `DTSTAMP:${stamp}`,
        `DTSTART;VALUE=DATE:${formatIcsDate(ev.start_date)}`,
        `DTEND;VALUE=DATE:${formatIcsDate(ev.end_date, 1)}`,
        `SUMMARY:${escapeIcs("FSMVÜ: " + ev.title)}`,
        `DESCRIPTION:${escapeIcs(desc)}`,
        `CATEGORIES:${escapeIcs(ev.category)}`,
        "END:VEVENT"
      );
    });

    lines.push("END:VCALENDAR");
    const blob = new Blob([lines.join("\r\n") + "\r\n"], { type: "text/calendar;charset=utf-8" });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    document.body.removeChild(a);
    setTimeout(() => URL.revokeObjectURL(url), 1000);
    showToast(`${filename} indirildi (${events.length} etkinlik). Telefon veya Outlook takviminize ekleyebilirsiniz.`);
  }

  function getUpcomingEvents(onlyCritical = false) {
    const today = getTodayLocal();
    const events = (DATA.calendar && DATA.calendar.events) || [];
    return events
      .filter((ev) => {
        if (onlyCritical && !ev.is_critical) return false;
        return parseIsoDate(ev.end_date).getTime() >= today.getTime();
      })
      .sort((a, b) => a.start_date.localeCompare(b.start_date));
  }

  function getCountdownInfo(ev) {
    const today = getTodayLocal();
    const start = parseIsoDate(ev.start_date);
    const end = parseIsoDate(ev.end_date);
    const diffStart = daysBetween(today, start);
    const diffEnd = daysBetween(today, end);

    if (diffStart <= 0 && diffEnd >= 0) {
      return {
        label: diffEnd === 0 ? "SON GÜN" : `DEVAM EDİYOR (${diffEnd} gün kaldı)`,
        shortLabel: diffEnd === 0 ? "BUGÜN SON" : "DEVAM EDİYOR",
        urgent: true,
        live: true,
      };
    }
    if (diffStart === 1) {
      return { label: "YARIN BAŞLIYOR", shortLabel: "YARIN", urgent: true, live: false };
    }
    if (diffStart > 1) {
      return {
        label: `${diffStart} gün kaldı`,
        shortLabel: `${diffStart} gün`,
        urgent: diffStart <= 7,
        live: false,
      };
    }
    return { label: "Tamamlandı", shortLabel: "Geçti", urgent: false, live: false };
  }

  function renderHeroUpcoming() {
    const listEl = document.getElementById("heroUpcomingList");
    if (!listEl) return;
    const upcoming = getUpcomingEvents(true).slice(0, 4);
    if (!upcoming.length) {
      listEl.innerHTML = `<div class="upcoming-mini-item"><div class="upcoming-mini-title">2026–2027 akademik takvim dönemi tamamlandı.</div></div>`;
      return;
    }
    listEl.innerHTML = upcoming
      .map((ev) => {
        const cd = getCountdownInfo(ev);
        return `
          <div class="upcoming-mini-item">
            <div>
              <div class="upcoming-mini-title">${escapeHtml(ev.title)}</div>
              <div class="upcoming-mini-date">${escapeHtml(ev.display_date)} · ${escapeHtml(ev.period)}</div>
            </div>
            <span class="countdown-pill ${cd.live || cd.urgent ? "live-now" : ""}">${escapeHtml(cd.shortLabel)}</span>
          </div>
        `;
      })
      .join("");
  }

  let activeCalendarPeriod = "ALL";
  let onlyUpcomingCalendar = false;

  function renderCalendarTab() {
    const cal = DATA.calendar || { events: [] };
    const senateEl = document.getElementById("calendarSenateSub");
    if (senateEl && cal.senate_decision) {
      senateEl.textContent = `Senato Karar Tarihi ve Sayısı: ${cal.senate_decision} · Toplam ${cal.total_events || cal.events.length} etkinlik`;
    }
    const noticeEl = document.getElementById("calendarKnownNotice");
    if (noticeEl && cal.known_notice) {
      noticeEl.textContent = cal.known_notice;
    }

    // Top 3 live countdown cards
    const cdGrid = document.getElementById("countdownGrid");
    if (cdGrid) {
      const top3 = getUpcomingEvents(true).slice(0, 3);
      cdGrid.innerHTML = top3
        .map((ev) => {
          const cd = getCountdownInfo(ev);
          return `
            <article class="countdown-card ${cd.urgent ? "urgent" : ""}">
              <div>
                <div class="doc-badges">
                  <span class="badge badge-teal">${escapeHtml(ev.period)}</span>
                  <span class="badge ${cd.urgent ? "badge-red" : "badge-gold"}">${escapeHtml(ev.category)}</span>
                </div>
                <div class="countdown-days" style="margin-top: 10px;">${escapeHtml(cd.label)}</div>
                <h3 class="doc-title" style="margin-top: 6px;">${escapeHtml(ev.title)}</h3>
                <div class="doc-meta" style="margin-top: 4px;">${escapeHtml(ev.display_date)}</div>
              </div>
              <div>
                <button type="button" class="btn btn-outline btn-sm" data-ics-single="${escapeHtml(ev.id)}">
                  + Takvime Ekle (.ics)
                </button>
              </div>
            </article>
          `;
        })
        .join("");

      cdGrid.querySelectorAll("[data-ics-single]").forEach((btn) => {
        btn.addEventListener("click", () => {
          const ev = cal.events.find((x) => x.id === btn.dataset.icsSingle);
          if (ev) downloadIcs([ev], `FSMVU_${ev.id}.ics`);
        });
      });
    }

    // Full filtered list
    const listEl = document.getElementById("calendarList");
    if (!listEl) return;
    const todayMs = getTodayLocal().getTime();
    const filtered = (cal.events || []).filter((ev) => {
      if (activeCalendarPeriod !== "ALL" && normTR(ev.period) !== normTR(activeCalendarPeriod)) return false;
      if (onlyUpcomingCalendar && parseIsoDate(ev.end_date).getTime() < todayMs) return false;
      return true;
    });

    if (!filtered.length) {
      listEl.innerHTML = `<div style="padding: 24px; color: var(--text-muted);">Seçili filtrede etkinlik bulunamadı.</div>`;
      return;
    }

    listEl.innerHTML = filtered
      .map((ev) => {
        const isPast = parseIsoDate(ev.end_date).getTime() < todayMs;
        const cd = getCountdownInfo(ev);
        return `
          <div class="calendar-row ${isPast ? "past" : ""} ${ev.has_typo_warning ? "has-warning" : ""}">
            <div>
              <div class="cal-date">${escapeHtml(ev.display_date)}</div>
              <div class="cal-period">${escapeHtml(ev.period)}</div>
            </div>
            <div>
              <div class="doc-badges" style="margin-bottom: 5px;">
                <span class="badge ${ev.category === "Sınav" ? "badge-red" : ev.category === "Resmî Tatil" ? "badge-gold" : "badge-teal"}">
                  ${escapeHtml(ev.category)}
                </span>
                ${!isPast ? `<span class="badge badge-slate">${escapeHtml(cd.label)}</span>` : `<span class="badge badge-slate">Tamamlandı</span>`}
                ${ev.has_typo_warning ? `<span class="badge badge-red">Tarih Doğrulama Uyarısı</span>` : ""}
              </div>
              <div class="cal-title">${escapeHtml(ev.title)}</div>
              ${ev.has_typo_warning ? `<div class="cal-warning-box">${escapeHtml(ev.warning_note)}</div>` : ""}
            </div>
            <div>
              <button type="button" class="btn btn-outline btn-sm" data-ics-row="${escapeHtml(ev.id)}">+ .ics</button>
            </div>
          </div>
        `;
      })
      .join("");

    listEl.querySelectorAll("[data-ics-row]").forEach((btn) => {
      btn.addEventListener("click", () => {
        const ev = cal.events.find((x) => x.id === btn.dataset.icsRow);
        if (ev) downloadIcs([ev], `FSMVU_${ev.id}.ics`);
      });
    });
  }

  function initCalendar() {
    renderHeroUpcoming();
    renderCalendarTab();

    const allEvents = () => (DATA.calendar && DATA.calendar.events) || [];
    const bindAll = (id) => {
      const btn = document.getElementById(id);
      if (btn) {
        btn.addEventListener("click", () => downloadIcs(allEvents(), "FSMVU_2026_2027_Akademik_Takvim.ics"));
      }
    };
    bindAll("heroDownloadAllIcsBtn");
    bindAll("downloadAllIcsBtn");

    const critBtn = document.getElementById("downloadCriticalIcsBtn");
    if (critBtn) {
      critBtn.addEventListener("click", () => {
        const crit = allEvents().filter((e) => e.is_critical);
        downloadIcs(crit, "FSMVU_2026_2027_Kritik_Tarihler.ics");
      });
    }

    document.querySelectorAll("#calendarPeriodPills .filter-pill").forEach((pill) => {
      pill.addEventListener("click", () => {
        activeCalendarPeriod = pill.dataset.period;
        document.querySelectorAll("#calendarPeriodPills .filter-pill").forEach((p) => p.classList.toggle("active", p === pill));
        renderCalendarTab();
      });
    });

    const toggle = document.getElementById("onlyUpcomingToggle");
    if (toggle) {
      toggle.addEventListener("change", () => {
        onlyUpcomingCalendar = toggle.checked;
        renderCalendarTab();
      });
    }
  }

  // =========================================================================
  // 7. Staff Offline KVKK Masking Tool (XXXXX) — 100% Client-Side
  // =========================================================================
  function maskPersonalData() {
    const inputEl = document.getElementById("kvkkInput");
    const outputEl = document.getElementById("kvkkOutput");
    const statsEl = document.getElementById("kvkkStatsRow");
    if (!inputEl || !outputEl || !statsEl) return;

    let text = inputEl.value;
    if (!text.trim()) {
      outputEl.value = "";
      statsEl.innerHTML = `<span class="badge badge-slate">Henüz metin girilmedi</span>`;
      return;
    }

    const counts = {
      email: 0,
      iban: 0,
      tc: 0,
      phone: 0,
      studentNo: 0,
      labeledName: 0,
      custom: 0,
    };

    const opt = (id) => {
      const el = document.getElementById(id);
      return el ? el.checked : true;
    };

    // 1. E-posta adresleri
    if (opt("optEmail")) {
      text = text.replace(/\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b/g, () => {
        counts.email += 1;
        return "XXXXX";
      });
    }

    // 2. IBAN (TR + 24 digits with optional spaces)
    if (opt("optIban")) {
      text = text.replace(/\bTR\s?\d{2}(?:\s?\d{4}){5}\s?\d{2}\b/gi, () => {
        counts.iban += 1;
        return "XXXXX";
      });
    }

    // 3. T.C. Kimlik No (11 haneli sayılar — telefon regex'inden ÖNCE çalışır!)
    if (opt("optTc")) {
      text = text.replace(/(?<!\d)[1-9]\d{10}(?!\d)/g, () => {
        counts.tc += 1;
        return "XXXXX";
      });
    }

    // 4. Telefon numaraları (+90, 05xx, 0212, (05xx), 5xx xxx xx xx)
    if (opt("optPhone")) {
      text = text.replace(
        /(?<!\d)(?:(?:\+90|0090|0)[ \t\-\(\)]*)?(?:5\d{2}|2\d{2}|3\d{2}|4\d{2})[ \t\-\(\)]*\d{3}[ \t\-]*\d{2}[ \t\-]*\d{2}(?!\d)/g,
        (match) => {
          const digits = match.replace(/\D/g, "");
          const hasPrefixOrSep = /^(\+90|0090|0)/.test(match.trim()) || /[\s\-\(\)]/.test(match);
          if (hasPrefixOrSep && digits.length >= 10 && digits.length <= 13) {
            counts.phone += 1;
            return "XXXXX";
          }
          return match;
        }
      );
    }

    // 5. Öğrenci / Okul Numarası (etiketli veya 8–10 haneli sayılar)
    if (opt("optStudentNo")) {
      text = text.replace(
        /((?:öğrenci|ogrenci|okul)[ \t]*(?:no|numarası|numarasi|num\.?)[ \t]*[:=\-]?[ \t]*)(\d{6,12})\b/gi,
        (_, prefix) => {
          counts.studentNo += 1;
          return `${prefix}XXXXX`;
        }
      );
      text = text.replace(/(?<!\d)\d{8,10}(?!\d)/g, () => {
        counts.studentNo += 1;
        return "XXXXX";
      });
    }

    // 6. Etiketli Ad-Soyad satırları ("Ad Soyad: ...", "Öğrenci Adı Soyadı: ...")
    if (opt("optLabeledName")) {
      text = text.replace(
        /((?:[ÖöOo][ĞğGg]renci[ \t]+)?(?:[Aa]d[ıiİI]?[ \t]+[Ss]oyad[ıiİI]?|[İiIı]sim[ \t]+[Ss]oyisim)[ \t]*[:=\-][ \t]*)([A-Za-zÇĞİÖŞÜçğıöşü]+(?:[ \t]+[A-Za-zÇĞİÖŞÜçğıöşü]+){1,3})/g,
        (_, prefix) => {
          counts.labeledName += 1;
          return `${prefix}XXXXX`;
        }
      );
    }

    // 7. Kullanıcının eklediği özel kelimeler
    const extraEl = document.getElementById("kvkkExtraWords");
    if (extraEl && extraEl.value.trim()) {
      const words = extraEl.value
        .split(",")
        .map((w) => w.trim())
        .filter((w) => w.length >= 2);
      words.forEach((w) => {
        const escaped = w.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
        text = text.replace(new RegExp(escaped, "gi"), () => {
          counts.custom += 1;
          return "XXXXX";
        });
      });
    }

    outputEl.value = text;
    const total = Object.values(counts).reduce((a, b) => a + b, 0);
    const pills = [
      `<span class="badge ${total > 0 ? "badge-eco" : "badge-slate"}">Toplam ${total} kişisel veri gizlendi</span>`,
    ];
    if (counts.tc) pills.push(`<span class="badge badge-red">T.C.: ${counts.tc}</span>`);
    if (counts.studentNo) pills.push(`<span class="badge badge-teal">Öğrenci No: ${counts.studentNo}</span>`);
    if (counts.phone) pills.push(`<span class="badge badge-gold">Telefon: ${counts.phone}</span>`);
    if (counts.email) pills.push(`<span class="badge badge-teal">E-posta: ${counts.email}</span>`);
    if (counts.iban) pills.push(`<span class="badge badge-red">IBAN: ${counts.iban}</span>`);
    if (counts.labeledName) pills.push(`<span class="badge badge-gold">Ad-Soyad: ${counts.labeledName}</span>`);
    if (counts.custom) pills.push(`<span class="badge badge-slate">Özel Kelime: ${counts.custom}</span>`);
    statsEl.innerHTML = pills.join("");
  }

  function initKvkkTool() {
    const inputEl = document.getElementById("kvkkInput");
    const extraEl = document.getElementById("kvkkExtraWords");
    const maskBtn = document.getElementById("kvkkMaskBtn");
    const copyBtn = document.getElementById("kvkkCopyBtn");
    const sampleBtn = document.getElementById("kvkkSampleBtn");
    const clearBtn = document.getElementById("kvkkClearBtn");

    if (inputEl) inputEl.addEventListener("input", maskPersonalData);
    if (extraEl) extraEl.addEventListener("input", maskPersonalData);
    if (maskBtn) {
      maskBtn.addEventListener("click", () => {
        maskPersonalData();
        showToast("Kişisel veriler tarayıcı içinde XXXXX olarak gizlendi.");
      });
    }

    document.querySelectorAll("#tab-kvkk input[type='checkbox']").forEach((cb) => {
      cb.addEventListener("change", maskPersonalData);
    });

    if (copyBtn) {
      copyBtn.addEventListener("click", () => {
        const out = document.getElementById("kvkkOutput");
        if (!out || !out.value.trim()) {
          showToast("Önce gizlenecek bir metin yapıştırın.");
          return;
        }
        copyText(out.value, "KVKK uyumlu temiz metin kopyalandı!");
      });
    }

    if (sampleBtn && inputEl) {
      sampleBtn.addEventListener("click", () => {
        inputEl.value =
          "Sayın Öğrenci İşleri Direktörlüğü,\n" +
          "Ad Soyad: Ahmet Demir\n" +
          "T.C. Kimlik No: 12345678902\n" +
          "Öğrenci No: 221401089\n" +
          "Telefon: 0532 456 78 90\n" +
          "E-posta: ahmet.demir@stu.fsm.edu.tr\n" +
          "IBAN: TR33 0006 1005 1978 6457 8413 26\n\n" +
          "2026-2027 Güz yarıyılı sonunda azami sürem dolduğu için 1. ve 2. ek sınav hakkımdan yararlanmak istiyorum.";
        maskPersonalData();
        showToast("Örnek metin dolduruldu ve otomatik gizlendi.");
      });
    }

    if (clearBtn && inputEl) {
      clearBtn.addEventListener("click", () => {
        inputEl.value = "";
        if (extraEl) extraEl.value = "";
        maskPersonalData();
      });
    }
  }

  // =========================================================================
  // 8. Official FAQs & NotebookLM Setup Guide
  // =========================================================================
  function renderFaqs() {
    const el = document.getElementById("faqList");
    if (!el) return;
    const faqs = DATA.faqs || [];
    el.innerHTML = faqs
      .map(
        (qa, idx) => `
        <div class="faq-item ${idx === 0 ? "open" : ""}">
          <button type="button" class="faq-trigger" aria-expanded="${idx === 0 ? "true" : "false"}">
            <span>${escapeHtml(qa.question)}</span>
            <span class="faq-chevron" aria-hidden="true">⌄</span>
          </button>
          <div class="faq-body">${escapeHtml(qa.answer)}</div>
        </div>
      `
      )
      .join("");

    el.querySelectorAll(".faq-trigger").forEach((btn) => {
      btn.addEventListener("click", () => {
        const item = btn.closest(".faq-item");
        const isOpen = item.classList.toggle("open");
        btn.setAttribute("aria-expanded", String(isOpen));
      });
    });
  }

  function renderGuideTab() {
    const spBox = document.getElementById("systemPromptBox");
    if (spBox) {
      spBox.textContent = DATA.system_prompt || "Sistem talimatı yüklenemedi.";
    }
    const copySpBtn = document.getElementById("copySystemPromptBtn");
    if (copySpBtn) {
      copySpBtn.addEventListener("click", () => {
        copyText(DATA.system_prompt || "", "NotebookLM Sistem Talimatı kopyalandı!");
      });
    }

    const summaryEl = document.getElementById("readyBundleSummary");
    const docs = DATA.documents || [];
    if (summaryEl) {
      summaryEl.textContent = `Toplam ${docs.length + 1} dosya (00_ANA_INDEKS_VE_SIK_SORULAR.md + ${docs.length} doğrulanmış resmî belge) tek seferde sürükle-bırak için hazır.`;
    }

    const tbody = document.getElementById("readyBundleTableBody");
    if (tbody) {
      const indexRow = `
        <tr style="background: var(--fsm-teal-lt); font-weight: 600;">
          <td>0</td>
          <td><code>00_ANA_INDEKS_VE_SIK_SORULAR.md</code></td>
          <td>Ana Harita &amp; İndeks</td>
          <td>Tüm Mevzuat Özet Haritası ve Sık Sorular</td>
          <td>Markdown</td>
        </tr>
      `;
      const docRows = docs
        .map((d, i) => {
          const sz = d.size_kb >= 1024 ? `${(d.size_kb / 1024).toFixed(1)} MB` : `${d.size_kb} KB`;
          return `
            <tr>
              <td>${i + 1}</td>
              <td><code>${escapeHtml(d.ready_file)}</code></td>
              <td>${escapeHtml(d.category_label)}</td>
              <td>${escapeHtml(d.title)}</td>
              <td>${d.type === "pdf" ? `PDF (${d.pages} s. · ${sz})` : `Markdown (${sz})`}</td>
            </tr>
          `;
        })
        .join("");
      tbody.innerHTML = indexRow + docRows;
    }
  }

  // =========================================================================
  // Bootstrap
  // =========================================================================
  document.addEventListener("DOMContentLoaded", () => {
    initNavigation();
    renderHeroStats();
    renderHomeQuickCards();
    initNotebookLauncher();
    initSearch();
    initModal();
    initLibrary();
    initCalendar();
    initKvkkTool();
    renderFaqs();
    renderGuideTab();
  });
})();
