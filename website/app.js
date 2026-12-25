(() => {
  "use strict";

  const cfg = window.SITE_CONFIG || {};
  const apiBase = String(cfg.apiBaseUrl || "https://updater.alcatrack.ir").replace(/\/+$/, "");
  const gameId = encodeURIComponent(cfg.gameId || "strongholdlegends");

  const toPersianDigits = (val) =>
    String(val).replace(/\d/g, (d) => "۰۱۲۳۴۵۶۷۸۹"[Number(d)]);

  const resolveMediaUrl = (raw) => {
    if (!raw) return "";
    if (/^https?:\/\//i.test(raw)) return raw;
    return `${apiBase}/${String(raw).replace(/^\/+/, "")}`;
  };

  const mediaFileUrl = (fileName) =>
    `${apiBase}/api/game/${gameId}/media/${encodeURIComponent(fileName)}`;

  const normalizeCategory = (rawCat, id) => {
    const friendly = cfg.friendlyComparisonText && cfg.friendlyComparisonText[id];
    if (friendly && friendly.category) return friendly.category;
    const text = String(rawCat || "");
    if (/HUD|رابط/i.test(text)) return "رابط بازی";
    if (/قلعه|معماری|دیوار|گرافیک و بافت/i.test(text)) return "قلعه و دیوار";
    return "محیط و آب";
  };

  const buildFallbackComparisons = () =>
    (cfg.fallbackComparisons || []).map((item) => {
      const f = (cfg.friendlyComparisonText && cfg.friendlyComparisonText[item.id]) || {};
      return {
        id: item.id,
        category: f.category || "محیط و آب",
        title: f.title || "مقایسه تصویر",
        description: f.description || "",
        beforeUrl: mediaFileUrl(item.beforeFile),
        afterUrl: mediaFileUrl(item.afterFile),
        thumbUrl: mediaFileUrl(item.thumbFile || item.afterFile),
        beforeLabel: "نسخه اصلی",
        afterLabel: "بازسازی‌شده"
      };
    });

  const buildFallbackGallery = () =>
    (cfg.fallbackGallery || []).map((item) => {
      const f = (cfg.friendlyGalleryText && cfg.friendlyGalleryText[item.id]) || {};
      return {
        id: item.id,
        title: f.title || "نمایی از بازی",
        caption: f.caption || "",
        category: f.category || "",
        imageUrl: mediaFileUrl(item.imageFile),
        thumbUrl: mediaFileUrl(item.thumbFile || item.imageFile)
      };
    });

  // اعمال لینک دانلود و متن‌های قابل تنظیم از config.js
  const applyConfigLinks = () => {
    const downloadUrl = cfg.installerUrl || "#install";
    const fileName = cfg.installerFileName || "";
    document.querySelectorAll(".js-download-link").forEach((el) => {
      el.setAttribute("href", downloadUrl);
      if (fileName && /^https?:\/\//i.test(downloadUrl) === false) {
        el.setAttribute("download", fileName);
      } else if (downloadUrl.endsWith(".exe")) {
        el.setAttribute("download", fileName || "");
      }
      el.setAttribute("rel", "noopener");
    });

    const sizeEl = document.getElementById("meta-installer-size");
    if (sizeEl && cfg.installerSizeText) {
      sizeEl.textContent = `حجم نصب‌کننده ${cfg.installerSizeText}`;
    }

    const verEl = document.getElementById("meta-installer-ver");
    if (verEl && cfg.installerVersion) {
      verEl.textContent = `v${String(cfg.installerVersion).replace(/^v/i, "")}`;
    }

    const installMeta = document.getElementById("install-meta-line");
    if (installMeta && cfg.installerSizeText && cfg.gameCompressedSizeText) {
      installMeta.textContent = `رایگان • ویندوز ۷، ۱۰ و ۱۱ (۶۴ بیتی) • حجم نصب‌کننده ${cfg.installerSizeText} • حجم دانلود بازی ${cfg.gameCompressedSizeText}`;
    }

    const communityLink = document.getElementById("community-link");
    if (communityLink && cfg.communityUrl) {
      communityLink.href = cfg.communityUrl;
      communityLink.textContent = cfg.communityLabel || "ارتباط با ما";
      communityLink.target = "_blank";
      communityLink.rel = "noopener noreferrer";
      communityLink.hidden = false;
    }
  };

  // منوی موبایل
  const setupMobileMenu = () => {
    const toggle = document.getElementById("menu-toggle");
    const nav = document.getElementById("site-nav");
    if (!toggle || !nav) return;

    const close = () => {
      nav.classList.remove("is-open");
      toggle.setAttribute("aria-expanded", "false");
    };

    toggle.addEventListener("click", () => {
      const open = nav.classList.toggle("is-open");
      toggle.setAttribute("aria-expanded", String(open));
    });

    nav.querySelectorAll("a").forEach((a) => a.addEventListener("click", close));
    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape") close();
    });
  };

  // کلاس کنترلر اسلایدر قبل/بعد با بزرگ‌نمایی و جابه‌جایی دقیق
  class SplitSliderController {
    constructor(opts) {
      this.stage = opts.stage;
      this.zoomLayer = opts.zoomLayer;
      this.beforeClip = opts.beforeClip;
      this.beforeImg = opts.beforeImg;
      this.afterImg = opts.afterImg;
      this.divider = opts.divider;
      this.handle = opts.handle;
      this.zoomReadout = opts.zoomReadout;
      this.zoomResetBtn = opts.zoomResetBtn || null;
      this.loader = opts.loader || null;
      this.errorBox = opts.errorBox || null;
      this.allowDirectWheelZoom = Boolean(opts.allowDirectWheelZoom);
      this.dynamicAspect = Boolean(opts.dynamicAspect);
      this.onLoadError = opts.onLoadError || null;

      this.splitRatio = 0.5;
      this.zoom = 1;
      this.panX = 0;
      this.panY = 0;
      this.draggingSplit = false;
      this.panning = false;
      this.panStartX = 0;
      this.panStartY = 0;
      this.panOriginX = 0;
      this.panOriginY = 0;
      this.loadToken = 0;

      this.bindEvents();
      this.render();
    }

    bindEvents() {
      const onSplitPointerDown = (e) => {
        if (e.button !== 0 && e.pointerType === "mouse") return;
        e.preventDefault();
        e.stopPropagation();
        this.draggingSplit = true;
        this.handle.setPointerCapture(e.pointerId);
        this.updateSplitFromClientX(e.clientX);
      };

      const onSplitPointerMove = (e) => {
        if (!this.draggingSplit) return;
        this.updateSplitFromClientX(e.clientX);
      };

      const onSplitPointerUp = (e) => {
        if (!this.draggingSplit) return;
        this.draggingSplit = false;
        try { this.handle.releasePointerCapture(e.pointerId); } catch (_) {}
      };

      this.handle.addEventListener("pointerdown", onSplitPointerDown);
      this.handle.addEventListener("pointermove", onSplitPointerMove);
      this.handle.addEventListener("pointerup", onSplitPointerUp);
      this.handle.addEventListener("pointercancel", onSplitPointerUp);

      // کلیک روی تصویر (در حالت زوم ۱۰۰٪ خط مقایسه را می‌آورد؛ در حالت زوم‌شده تصویر را جابه‌جا می‌کند)
      this.stage.addEventListener("pointerdown", (e) => {
        if (e.target === this.handle || this.handle.contains(e.target)) return;
        if (e.button !== 0 && e.pointerType === "mouse") return;
        if (this.zoom > 1.01) {
          this.panning = true;
          this.panStartX = e.clientX;
          this.panStartY = e.clientY;
          this.panOriginX = this.panX;
          this.panOriginY = this.panY;
          this.stage.classList.add("is-panning");
          this.stage.setPointerCapture(e.pointerId);
        } else {
          this.draggingSplit = true;
          this.stage.setPointerCapture(e.pointerId);
          this.updateSplitFromClientX(e.clientX);
        }
      });

      this.stage.addEventListener("pointermove", (e) => {
        if (this.panning) {
          this.panX = this.panOriginX + (e.clientX - this.panStartX);
          this.panY = this.panOriginY + (e.clientY - this.panStartY);
          this.clampPan();
          this.render();
        } else if (this.draggingSplit) {
          this.updateSplitFromClientX(e.clientX);
        }
      });

      const endStagePointer = (e) => {
        if (this.panning) {
          this.panning = false;
          this.stage.classList.remove("is-panning");
          try { this.stage.releasePointerCapture(e.pointerId); } catch (_) {}
        }
        if (this.draggingSplit) {
          this.draggingSplit = false;
          try { this.stage.releasePointerCapture(e.pointerId); } catch (_) {}
        }
      };

      this.stage.addEventListener("pointerup", endStagePointer);
      this.stage.addEventListener("pointercancel", endStagePointer);

      // دابل کلیک برای زوم سریع ۲ برابر یا بازنشانی
      this.stage.addEventListener("dblclick", (e) => {
        if (e.target === this.handle || this.handle.contains(e.target)) return;
        this.setZoom(this.zoom > 1.1 ? 1 : 2);
      });

      // روی صفحه اصلی فقط با Ctrl+اسکرول زوم می‌کنیم تا اسکرول صفحه مختل نشود؛ در مودال تمام‌صفحه مستقیم کار می‌کند
      this.stage.addEventListener("wheel", (e) => {
        if (!this.allowDirectWheelZoom && !e.ctrlKey && !e.metaKey) return;
        e.preventDefault();
        const delta = e.deltaY < 0 ? 0.35 : -0.35;
        this.setZoom(this.zoom + delta);
      }, { passive: false });

      // کنترل با کیبورد
      this.handle.addEventListener("keydown", (e) => {
        const step = e.shiftKey ? 0.1 : 0.03;
        if (e.key === "ArrowLeft") {
          e.preventDefault();
          this.setSplit(this.splitRatio - step);
        } else if (e.key === "ArrowRight") {
          e.preventDefault();
          this.setSplit(this.splitRatio + step);
        } else if (e.key === "Home") {
          e.preventDefault();
          this.setSplit(0);
        } else if (e.key === "End") {
          e.preventDefault();
          this.setSplit(1);
        }
      });

      // تنظیم مجدد clip با تغییر اندازه پنجره
      if (window.ResizeObserver) {
        new ResizeObserver(() => {
          this.clampPan();
          this.render();
        }).observe(this.stage);
      }
      window.addEventListener("resize", () => {
        this.clampPan();
        this.render();
      });
    }

    updateSplitFromClientX(clientX) {
      const rect = this.stage.getBoundingClientRect();
      if (rect.width <= 0) return;
      const ratio = Math.min(1, Math.max(0, (clientX - rect.left) / rect.width));
      this.setSplit(ratio);
    }

    setSplit(ratio) {
      this.splitRatio = Math.min(1, Math.max(0, ratio));
      this.render();
    }

    setZoom(nextZoom) {
      this.zoom = Math.min(4, Math.max(1, Math.round(nextZoom * 100) / 100));
      if (this.zoom <= 1.001) {
        this.zoom = 1;
        this.panX = 0;
        this.panY = 0;
      }
      this.clampPan();
      this.render();
    }

    resetView() {
      this.zoom = 1;
      this.panX = 0;
      this.panY = 0;
      this.render();
    }

    clampPan() {
      const rect = this.stage.getBoundingClientRect();
      const maxX = Math.max(0, (rect.width * this.zoom - rect.width) / 2);
      const maxY = Math.max(0, (rect.height * this.zoom - rect.height) / 2);
      this.panX = Math.min(maxX, Math.max(-maxX, this.panX));
      this.panY = Math.min(maxY, Math.max(-maxY, this.panY));
    }

    render() {
      const rect = this.stage.getBoundingClientRect();
      const w = rect.width || 1;
      const splitPx = w * this.splitRatio;

      this.divider.style.left = `${(this.splitRatio * 100).toFixed(3)}%`;
      this.handle.setAttribute("aria-valuenow", String(Math.round(this.splitRatio * 100)));

      this.zoomLayer.style.transform = `translate(${this.panX.toFixed(1)}px, ${this.panY.toFixed(1)}px) scale(${this.zoom})`;
      this.stage.classList.toggle("is-zoomed", this.zoom > 1.01);

      // تبدیل خط مقایسه از مختصات دید به مختصات داخلی لایه بزرگ‌نمایی‌شده تا درز تصویر دقیقاً منطبق بماند
      const centerX = w / 2;
      const splitLocalX = centerX + (splitPx - centerX - this.panX) / Math.max(0.01, this.zoom);
      const rightInset = Math.min(w, Math.max(0, w - splitLocalX));
      this.beforeClip.style.clipPath = `inset(0 ${rightInset.toFixed(2)}px 0 0)`;

      if (this.zoomReadout) {
        this.zoomReadout.textContent = `${Math.round(this.zoom * 100)}%`;
      }
      if (this.zoomResetBtn) {
        this.zoomResetBtn.hidden = this.zoom <= 1.01;
      }
    }

    loadPair(pair) {
      if (!pair) return Promise.resolve();
      const token = ++this.loadToken;
      if (this.loader) this.loader.classList.add("is-visible");
      if (this.errorBox) this.errorBox.hidden = true;
      this.resetView();

      const loadImage = (src) =>
        new Promise((resolve, reject) => {
          const img = new Image();
          img.decoding = "async";
          img.onload = () => resolve(img);
          img.onerror = () => reject(new Error(`Failed to load ${src}`));
          img.src = src;
        });

      return Promise.all([loadImage(pair.beforeUrl), loadImage(pair.afterUrl)])
        .then(([beforeLoaded, afterLoaded]) => {
          if (token !== this.loadToken) return;
          if (this.dynamicAspect && afterLoaded.naturalWidth > 0 && afterLoaded.naturalHeight > 0) {
            this.stage.style.aspectRatio = `${afterLoaded.naturalWidth} / ${afterLoaded.naturalHeight}`;
          }
          this.beforeImg.src = beforeLoaded.src;
          this.afterImg.src = afterLoaded.src;
          this.beforeImg.alt = `${pair.beforeLabel || "نسخه اصلی"} — ${pair.title}`;
          this.afterImg.alt = `${pair.afterLabel || "بازسازی‌شده"} — ${pair.title}`;
          if (this.loader) this.loader.classList.remove("is-visible");
          requestAnimationFrame(() => this.render());
        })
        .catch(() => {
          if (token !== this.loadToken) return;
          if (this.loader) this.loader.classList.remove("is-visible");
          if (this.errorBox) this.errorBox.hidden = false;
          if (this.onLoadError) this.onLoadError(pair);
        });
    }
  }

  // وضعیت کل صفحه
  let allComparisons = buildFallbackComparisons();
  let filteredComparisons = [...allComparisons];
  let activeCompareIdx = 0;
  let activeFilter = "all";
  let galleryItems = buildFallbackGallery();
  let activeLightboxIdx = 0;

  const els = {
    compareCat: document.getElementById("compare-cat"),
    compareTitle: document.getElementById("compare-title"),
    compareDesc: document.getElementById("compare-desc"),
    compareCounter: document.getElementById("compare-counter"),
    compareThumbs: document.getElementById("compare-thumbs"),
    badgeBefore: document.getElementById("badge-before"),
    badgeAfter: document.getElementById("badge-after"),
    filters: document.getElementById("compare-filters"),
    compareModal: document.getElementById("compare-modal"),
    compareModalTitle: document.getElementById("compare-modal-title"),
    compareModalCounter: document.getElementById("compare-modal-counter"),
    lightboxModal: document.getElementById("lightbox-modal"),
    lightboxImg: document.getElementById("lightbox-img"),
    lightboxLoader: document.getElementById("lightbox-loader"),
    lightboxError: document.getElementById("lightbox-error"),
    lightboxRetryBtn: document.getElementById("lightbox-retry-btn"),
    lightboxTitle: document.getElementById("lightbox-title"),
    lightboxCaption: document.getElementById("lightbox-caption"),
    lightboxCounter: document.getElementById("lightbox-counter"),
    lightboxPrevBtn: document.getElementById("lightbox-prev"),
    lightboxNextBtn: document.getElementById("lightbox-next"),
    galleryGrid: document.getElementById("gallery-grid"),
    featureImg: document.getElementById("feature-visual-img"),
    featureImgBtn: document.getElementById("feature-img-btn")
  };

  const mainSlider = new SplitSliderController({
    stage: document.getElementById("compare-stage"),
    zoomLayer: document.getElementById("compare-zoom-layer"),
    beforeClip: document.getElementById("compare-before-clip"),
    beforeImg: document.getElementById("compare-before-img"),
    afterImg: document.getElementById("compare-after-img"),
    divider: document.getElementById("compare-divider"),
    handle: document.getElementById("compare-handle"),
    zoomReadout: document.getElementById("zoom-readout"),
    zoomResetBtn: document.getElementById("zoom-reset-btn"),
    loader: document.getElementById("compare-loader"),
    errorBox: document.getElementById("compare-error"),
    dynamicAspect: true
  });

  const modalSlider = new SplitSliderController({
    stage: document.getElementById("modal-compare-stage"),
    zoomLayer: document.getElementById("modal-zoom-layer"),
    beforeClip: document.getElementById("modal-before-clip"),
    beforeImg: document.getElementById("modal-before-img"),
    afterImg: document.getElementById("modal-after-img"),
    divider: document.getElementById("modal-compare-divider"),
    handle: document.getElementById("modal-compare-handle"),
    zoomReadout: document.getElementById("modal-zoom-readout"),
    allowDirectWheelZoom: true,
    dynamicAspect: true
  });

  const renderThumbs = () => {
    if (!els.compareThumbs) return;
    els.compareThumbs.innerHTML = "";
    filteredComparisons.forEach((pair, idx) => {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "thumb-btn" + (idx === activeCompareIdx ? " is-active" : "");
      btn.setAttribute("role", "listitem");
      btn.setAttribute("aria-label", `نمایش مقایسه: ${pair.title}`);

      const wrap = document.createElement("div");
      wrap.className = "thumb-img-wrap";
      const img = document.createElement("img");
      img.src = pair.thumbUrl || pair.afterUrl;
      img.alt = "";
      img.loading = "lazy";
      wrap.appendChild(img);

      const label = document.createElement("span");
      label.className = "thumb-label";
      label.textContent = pair.title;

      btn.appendChild(wrap);
      btn.appendChild(label);
      btn.addEventListener("click", () => selectComparison(idx));
      els.compareThumbs.appendChild(btn);
    });
  };

  const scrollThumbIntoStrip = (btn) => {
    const strip = els.compareThumbs;
    if (!strip || !btn) return;
    const stripRect = strip.getBoundingClientRect();
    const btnRect = btn.getBoundingClientRect();
    const delta = (btnRect.left + btnRect.width / 2) - (stripRect.left + stripRect.width / 2);
    if (Math.abs(delta) > 8) {
      strip.scrollBy({ left: delta, behavior: "smooth" });
    }
  };

  const selectComparison = (idx, keepSplit = false, scrollStrip = true) => {
    if (!filteredComparisons.length) return;
    activeCompareIdx = (idx + filteredComparisons.length) % filteredComparisons.length;
    const pair = filteredComparisons[activeCompareIdx];

    if (els.compareCat) els.compareCat.textContent = pair.category || "";
    if (els.compareTitle) els.compareTitle.textContent = pair.title || "";
    if (els.compareDesc) els.compareDesc.textContent = pair.description || "";
    if (els.compareCounter) {
      els.compareCounter.textContent = `${toPersianDigits(activeCompareIdx + 1)} از ${toPersianDigits(filteredComparisons.length)}`;
    }
    if (els.badgeBefore) els.badgeBefore.textContent = pair.beforeLabel || "نسخه اصلی";
    if (els.badgeAfter) els.badgeAfter.textContent = pair.afterLabel || "بازسازی‌شده";

    document.querySelectorAll(".thumb-btn").forEach((b, i) => {
      b.classList.toggle("is-active", i === activeCompareIdx);
      if (scrollStrip && i === activeCompareIdx) {
        scrollThumbIntoStrip(b);
      }
    });

    if (!keepSplit) mainSlider.setSplit(0.5);
    mainSlider.loadPair(pair);

    // پیش‌بارگذاری نرم تصویر بعدی برای جابه‌جایی سریع‌تر
    if (filteredComparisons.length > 1) {
      const nextPair = filteredComparisons[(activeCompareIdx + 1) % filteredComparisons.length];
      [nextPair.beforeUrl, nextPair.afterUrl].forEach((u) => {
        const pre = new Image();
        pre.src = u;
      });
    }
  };

  const applyFilter = (filter) => {
    activeFilter = filter;
    filteredComparisons = filter === "all"
      ? [...allComparisons]
      : allComparisons.filter((p) => p.category === filter);
    if (!filteredComparisons.length) filteredComparisons = [...allComparisons];
    activeCompareIdx = 0;

    if (els.filters) {
      els.filters.querySelectorAll(".filter-tab").forEach((tab) => {
        const active = tab.dataset.filter === filter;
        tab.classList.toggle("is-active", active);
        tab.setAttribute("aria-selected", String(active));
      });
    }
    renderThumbs();
    selectComparison(0);
  };

  const renderGallery = () => {
    if (!els.galleryGrid) return;
    els.galleryGrid.innerHTML = "";
    galleryItems.forEach((item, idx) => {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "gallery-item";
      btn.setAttribute("aria-label", `مشاهده بزرگ‌تر: ${item.title}`);

      const img = document.createElement("img");
      img.src = item.thumbUrl || item.imageUrl;
      img.alt = item.title;
      img.loading = "lazy";

      const meta = document.createElement("div");
      meta.className = "gallery-meta";
      const st = document.createElement("strong");
      st.textContent = item.title;
      const sp = document.createElement("span");
      sp.textContent = item.caption;
      meta.appendChild(st);
      meta.appendChild(sp);

      btn.appendChild(img);
      btn.appendChild(meta);
      btn.addEventListener("click", () => openLightbox(idx));
      els.galleryGrid.appendChild(btn);
    });

    // تصویر معرفی بخش بصری را از همان عکس دیوار قلعه لانچر پر می‌کنیم
    const featured = galleryItems.find((g) => g.id === "3") || galleryItems[0];
    if (featured && els.featureImg) {
      els.featureImg.src = featured.imageUrl;
      if (els.featureImgBtn) {
        els.featureImgBtn.dataset.src = featured.imageUrl;
        els.featureImgBtn.dataset.title = featured.title;
      }
    }
  };

  // مودال تمام‌صفحه مقایسه
  const openCompareModal = () => {
    const pair = filteredComparisons[activeCompareIdx];
    if (!pair || !els.compareModal) return;
    els.compareModal.hidden = false;
    document.body.style.overflow = "hidden";
    if (els.compareModalTitle) els.compareModalTitle.textContent = pair.title;
    if (els.compareModalCounter) {
      els.compareModalCounter.textContent = `${toPersianDigits(activeCompareIdx + 1)} از ${toPersianDigits(filteredComparisons.length)}`;
    }
    modalSlider.setSplit(mainSlider.splitRatio);
    modalSlider.loadPair(pair);
    document.getElementById("compare-modal-close")?.focus();
  };

  const closeCompareModal = () => {
    if (!els.compareModal || els.compareModal.hidden) return;
    els.compareModal.hidden = true;
    document.body.style.overflow = "";
    mainSlider.setSplit(modalSlider.splitRatio);
    document.getElementById("compare-fullscreen-btn")?.focus();
  };

  // لایت‌باکس گالری با اسکلتون لودینگ و جلوگیری از نمایش عکس قبلی هنگام دریافت عکس جدید
  let lightboxLoadToken = 0;
  let lastLightboxSrc = "";
  let lastLightboxAlt = "";
  let lightboxIsStandalone = false;

  const setLightboxNavVisible = (visible) => {
    if (els.lightboxPrevBtn) els.lightboxPrevBtn.hidden = !visible;
    if (els.lightboxNextBtn) els.lightboxNextBtn.hidden = !visible;
  };

  const loadLightboxImage = (src, alt, onLoaded) => {
    const token = ++lightboxLoadToken;
    lastLightboxSrc = src;
    lastLightboxAlt = alt || "";

    if (els.lightboxError) els.lightboxError.hidden = true;
    if (els.lightboxImg) {
      els.lightboxImg.classList.add("is-loading");
      els.lightboxImg.alt = lastLightboxAlt;
    }
    if (els.lightboxLoader) els.lightboxLoader.hidden = false;

    const probe = new Image();
    probe.decoding = "async";
    probe.onload = () => {
      if (token !== lightboxLoadToken) return;
      if (els.lightboxImg) {
        els.lightboxImg.src = probe.src;
        els.lightboxImg.classList.remove("is-loading");
      }
      if (els.lightboxLoader) els.lightboxLoader.hidden = true;
      if (typeof onLoaded === "function") onLoaded();
    };
    probe.onerror = () => {
      if (token !== lightboxLoadToken) return;
      if (els.lightboxLoader) els.lightboxLoader.hidden = true;
      if (els.lightboxError) els.lightboxError.hidden = false;
    };
    probe.src = src;
  };

  const preloadGalleryNeighbors = (idx) => {
    if (galleryItems.length < 2) return;
    [
      galleryItems[(idx + 1) % galleryItems.length],
      galleryItems[(idx - 1 + galleryItems.length) % galleryItems.length]
    ].forEach((neighbor) => {
      if (neighbor?.imageUrl) {
        const pre = new Image();
        pre.src = neighbor.imageUrl;
      }
    });
  };

  const showLightboxItem = (idx) => {
    if (!galleryItems.length) return;
    lightboxIsStandalone = false;
    setLightboxNavVisible(galleryItems.length > 1);
    activeLightboxIdx = (idx + galleryItems.length) % galleryItems.length;
    const item = galleryItems[activeLightboxIdx];
    if (els.lightboxTitle) els.lightboxTitle.textContent = item.title;
    if (els.lightboxCaption) els.lightboxCaption.textContent = item.caption || "";
    if (els.lightboxCounter) {
      els.lightboxCounter.textContent = `${toPersianDigits(activeLightboxIdx + 1)} از ${toPersianDigits(galleryItems.length)}`;
    }
    loadLightboxImage(item.imageUrl, item.title, () => preloadGalleryNeighbors(activeLightboxIdx));
  };

  const openLightbox = (idx) => {
    if (!els.lightboxModal) return;
    els.lightboxModal.hidden = false;
    document.body.style.overflow = "hidden";
    showLightboxItem(idx);
    document.getElementById("lightbox-close")?.focus();
  };

  const openStandaloneImage = (src, title) => {
    if (!src) return;
    const found = galleryItems.findIndex((g) => g.imageUrl === src);
    if (found >= 0) {
      openLightbox(found);
      return;
    }
    if (!els.lightboxModal) return;
    lightboxIsStandalone = true;
    setLightboxNavVisible(false);
    els.lightboxModal.hidden = false;
    document.body.style.overflow = "hidden";
    if (els.lightboxTitle) els.lightboxTitle.textContent = title || "";
    if (els.lightboxCaption) els.lightboxCaption.textContent = "";
    if (els.lightboxCounter) els.lightboxCounter.textContent = "";
    loadLightboxImage(src, title || "");
    document.getElementById("lightbox-close")?.focus();
  };

  const closeLightbox = () => {
    if (!els.lightboxModal || els.lightboxModal.hidden) return;
    lightboxLoadToken++;
    els.lightboxModal.hidden = true;
    document.body.style.overflow = "";
    if (els.lightboxLoader) els.lightboxLoader.hidden = true;
    if (els.lightboxError) els.lightboxError.hidden = true;
  };

  // دریافت محتوای زنده از همان API لانچر (در صورت نبود اتصال، لیست دقیق پشتیبان استفاده می‌شود)
  const fetchLauncherContent = async () => {
    try {
      const controller = new AbortController();
      const timer = setTimeout(() => controller.abort(), 6500);
      const resp = await fetch(`${apiBase}/api/game/${gameId}/content`, {
        signal: controller.signal
      });
      clearTimeout(timer);
      if (!resp.ok) return;
      const data = await resp.json();

      if (Array.isArray(data.comparisons) && data.comparisons.length > 0) {
        const prevPair = filteredComparisons[activeCompareIdx];
        const thumbById = new Map(
          (cfg.fallbackComparisons || []).map((x) => [x.id, mediaFileUrl(x.thumbFile || x.afterFile)])
        );
        const incoming = data.comparisons.map((cp) => {
          const friendly = (cfg.friendlyComparisonText && cfg.friendlyComparisonText[cp.id]) || {};
          const afterUrl = resolveMediaUrl(cp.afterUrl);
          const beforeUrl = resolveMediaUrl(cp.beforeUrl);
          const fallbackThumb = thumbById.get(cp.id);
          return {
            id: cp.id || "",
            category: normalizeCategory(cp.category, cp.id),
            title: friendly.title || cp.title || "مقایسه تصویر",
            description: friendly.description || cp.description || "",
            beforeUrl,
            afterUrl,
            thumbUrl: fallbackThumb || afterUrl,
            beforeLabel: cp.beforeLabel || "نسخه اصلی",
            afterLabel: cp.afterLabel || "بازسازی‌شده"
          };
        });

        const sameSignature =
          incoming.length === allComparisons.length &&
          incoming.every((p, i) =>
            p.id === allComparisons[i].id &&
            p.beforeUrl === allComparisons[i].beforeUrl &&
            p.afterUrl === allComparisons[i].afterUrl
          );

        if (!sameSignature) {
          allComparisons = incoming;
          filteredComparisons = activeFilter === "all"
            ? [...allComparisons]
            : allComparisons.filter((p) => p.category === activeFilter);
          if (!filteredComparisons.length) filteredComparisons = [...allComparisons];
          const keptIdx = prevPair ? filteredComparisons.findIndex((p) => p.id === prevPair.id) : 0;
          activeCompareIdx = keptIdx >= 0 ? keptIdx : 0;
          renderThumbs();
          selectComparison(activeCompareIdx, true, false);
        }
      }

      if (Array.isArray(data.gallery) && data.gallery.length > 0) {
        const incomingGallery = data.gallery.map((g) => {
          const friendly = (cfg.friendlyGalleryText && cfg.friendlyGalleryText[g.id]) || {};
          const imageUrl = resolveMediaUrl(g.imageUrl);
          return {
            id: g.id || "",
            title: friendly.title || g.title || "نمایی از بازی",
            caption: friendly.caption || g.caption || "",
            category: friendly.category || g.category || "",
            imageUrl,
            thumbUrl: g.thumbUrl ? resolveMediaUrl(g.thumbUrl) : imageUrl
          };
        });

        const sameGallery =
          incomingGallery.length === galleryItems.length &&
          incomingGallery.every((g, i) =>
            g.id === galleryItems[i].id &&
            g.imageUrl === galleryItems[i].imageUrl
          );

        if (!sameGallery) {
          galleryItems = incomingGallery;
          renderGallery();
        }
      }
    } catch (_) {
      // اگر سرور موقتاً پاسخ نداد، همان آدرس‌های دقیق لانچر در fallback از قبل رندر شده‌اند
    }
  };

  // اتصال دکمه‌ها
  const bindUI = () => {
    els.filters?.querySelectorAll(".filter-tab").forEach((tab) => {
      tab.addEventListener("click", () => applyFilter(tab.dataset.filter || "all"));
    });

    document.getElementById("compare-prev-btn")?.addEventListener("click", () => selectComparison(activeCompareIdx - 1));
    document.getElementById("compare-next-btn")?.addEventListener("click", () => selectComparison(activeCompareIdx + 1));
    document.getElementById("compare-retry-btn")?.addEventListener("click", () => selectComparison(activeCompareIdx, true));

    document.getElementById("zoom-in-btn")?.addEventListener("click", () => mainSlider.setZoom(mainSlider.zoom + 0.5));
    document.getElementById("zoom-out-btn")?.addEventListener("click", () => mainSlider.setZoom(mainSlider.zoom - 0.5));
    document.getElementById("zoom-reset-btn")?.addEventListener("click", () => mainSlider.resetView());
    document.getElementById("compare-fullscreen-btn")?.addEventListener("click", openCompareModal);

    document.getElementById("modal-zoom-in")?.addEventListener("click", () => modalSlider.setZoom(modalSlider.zoom + 0.5));
    document.getElementById("modal-zoom-out")?.addEventListener("click", () => modalSlider.setZoom(modalSlider.zoom - 0.5));
    document.getElementById("compare-modal-close")?.addEventListener("click", closeCompareModal);
    els.compareModal?.addEventListener("click", (e) => {
      if (e.target === els.compareModal) closeCompareModal();
    });

    document.getElementById("lightbox-close")?.addEventListener("click", closeLightbox);
    document.getElementById("lightbox-prev")?.addEventListener("click", () => showLightboxItem(activeLightboxIdx - 1));
    document.getElementById("lightbox-next")?.addEventListener("click", () => showLightboxItem(activeLightboxIdx + 1));
    els.lightboxRetryBtn?.addEventListener("click", () => {
      if (lastLightboxSrc) loadLightboxImage(lastLightboxSrc, lastLightboxAlt);
    });
    els.lightboxModal?.addEventListener("click", (e) => {
      if (e.target === els.lightboxModal) closeLightbox();
    });

    document.querySelectorAll(".js-open-image").forEach((btn) => {
      btn.addEventListener("click", () => {
        openStandaloneImage(btn.dataset.src, btn.dataset.title);
      });
    });

    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape") {
        closeCompareModal();
        closeLightbox();
      } else if (els.lightboxModal && !els.lightboxModal.hidden && !lightboxIsStandalone) {
        if (e.key === "ArrowRight") showLightboxItem(activeLightboxIdx + 1);
        if (e.key === "ArrowLeft") showLightboxItem(activeLightboxIdx - 1);
      }
    });
  };

  // شروع اجرا
  applyConfigLinks();
  setupMobileMenu();
  bindUI();
  renderThumbs();
  selectComparison(0, false, false);
  renderGallery();
  fetchLauncherContent();
})();
