// File Context Menu for AGY Pet (open in Explorer/Finder, open HTML in default browser, open file, copy, attach).
// Registers on globalThis.__agCsFeatures.fileMenu.
(function (root, factory) {
  const feature = factory();
  if (typeof module === 'object' && module.exports) module.exports = feature;
  else {
    root.__agCsFeatures = root.__agCsFeatures || {};
    root.__agCsFeatures.fileMenu = feature;
  }
})(typeof globalThis !== 'undefined' ? globalThis : window, function () {
  const COMPOSER_EDITOR_SEL = '[data-testid="agent-input-box"] [contenteditable="true"]';
  const FILE_LINK_SEL =
    'a[href^="file://"], [data-uri^="file://"], [data-path], [data-file-path], [data-filepath], [role="treeitem"][data-uri^="file://"]';
  const CHIP_CANDIDATE_SEL =
    'a, button, [role="treeitem"], [role="button"], [data-testid*="file"], [data-testid*="artifact"], code';
  const LINE_COL_ANCHOR_RE = /#(?:L?\d+(?::C?\d+)?(?:-L?\d+(?::C?\d+)?)?)$/i;

  function stripAnchorAndQuery(raw) {
    const s = String(raw || '').trim();
    if (!s) return '';
    return s.split('?')[0].replace(LINE_COL_ANCHOR_RE, '');
  }

  function decodeFileUri(rawUri) {
    const s = String(rawUri || '').trim();
    if (!s) return '';
    if (!/^file:\/\//i.test(s)) return stripAnchorAndQuery(s);
    const clean = stripAnchorAndQuery(s);
    let p = clean.replace(/^file:\/\//i, '');
    if (/^localhost\//i.test(p)) p = p.slice('localhost'.length);
    else if (/^127\.0\.0\.1\//i.test(p)) p = p.slice('127.0.0.1'.length);
    try {
      p = decodeURIComponent(p);
    } catch {}
    if (/^\/[a-zA-Z]:\//.test(p)) p = p.slice(1);
    return p;
  }

  function isAbsoluteLocalPath(raw) {
    const s = String(raw || '').trim();
    if (!s || /[\r\n\x00-\x1f]/.test(s)) return false;
    if (/^(?:\\\\|\/\/)/.test(s)) return false;
    if (/^[a-zA-Z]:[\\/]/.test(s)) return true;
    if (s.startsWith('/') && !s.startsWith('//') && s.length > 1) return true;
    return false;
  }

  function toFileUri(rawPath) {
    const s = String(rawPath || '').trim();
    if (!s) return '';
    if (/^file:\/\//i.test(s)) return s;
    if (/^[a-zA-Z]:[\\/]/.test(s)) {
      const normalized = s.replace(/\\/g, '/');
      return `file:///${encodeURI(normalized).replace(/#/g, '%23').replace(/\?/g, '%3F')}`;
    }
    if (s.startsWith('/') && !s.startsWith('//')) {
      return `file://${encodeURI(s).replace(/#/g, '%23').replace(/\?/g, '%3F')}`;
    }
    return '';
  }

  function isHtmlPath(rawUriOrPath) {
    const clean = stripAnchorAndQuery(decodeFileUri(rawUriOrPath));
    return /\.html?$/i.test(clean);
  }

  function safeClosest(el, sel) {
    if (!el || typeof el.closest !== 'function') return null;
    try {
      return el.closest(sel);
    } catch {
      return null;
    }
  }

  function extractFileUriFromTarget(target) {
    if (!target || typeof target.closest !== 'function') return null;
    // Do not hijack context menu inside our own plugin UI or composer input box
    if (safeClosest(target, '.ag-cs-file-menu, .ag-cs-neko-menu, .ag-cs-ctx-popover, .ag-cs-effort-popover, #ag-cs-settings-sec')) {
      return null;
    }

    const direct = safeClosest(target, FILE_LINK_SEL);
    if (direct) {
      const raw =
        direct.getAttribute('data-uri') ||
        direct.getAttribute('href') ||
        direct.getAttribute('data-path') ||
        direct.getAttribute('data-file-path') ||
        direct.getAttribute('data-filepath') ||
        '';
      const uri = toFileUri(raw);
      if (uri) return { uri, el: direct };
    }

    // Walk React Fiber props on file chips, artifact cards, links, and tree items
    const chip = safeClosest(target, CHIP_CANDIDATE_SEL);
    if (chip) {
      try {
        const k = Object.keys(chip).find((x) => x.startsWith('__reactFiber$'));
        let node = k ? chip[k] : null;
        let steps = 0;
        while (node && steps < 22) {
          steps++;
          const p = node.memoizedProps || node.pendingProps;
          if (p && typeof p === 'object') {
            const cands = [
              p.uri,
              p.fileUri,
              p.absolutePathUri,
              p.filePath,
              p.path,
              p.href,
              p.item?.uri,
              p.item?.fileUri,
              p.item?.absolutePathUri,
              p.item?.filePath,
              p.item?.path,
              p.node?.uri,
              p.node?.fileUri,
              p.node?.path,
              p.file?.uri,
              p.file?.path,
            ];
            for (const c of cands) {
              if (typeof c === 'string') {
                const uri = toFileUri(c);
                if (uri) return { uri, el: chip };
              }
            }
          }
          node = node.return;
        }
      } catch {}

      const titleAttr = String(chip.getAttribute?.('title') || '').trim();
      if (isAbsoluteLocalPath(titleAttr)) {
        const uri = toFileUri(titleAttr);
        if (uri) return { uri, el: chip };
      }
      if (chip.tagName === 'A' || chip.tagName === 'CODE') {
        const txt = String(chip.textContent || '').trim();
        if (txt.length <= 512 && isAbsoluteLocalPath(txt)) {
          const uri = toFileUri(txt);
          if (uri) return { uri, el: chip };
        }
      }
    }
    return null;
  }

  function findMainComposerEditor() {
    const boxes = Array.from(document.querySelectorAll('[data-testid="agent-input-box"]'));
    const mainBox = boxes.find((b) => !b.closest('[data-testid="subagent-tab-conversation"]')) || boxes[0] || null;
    const scoped = mainBox ? mainBox.querySelector('[contenteditable="true"]') : null;
    if (scoped) return scoped;
    const eds = Array.from(document.querySelectorAll(COMPOSER_EDITOR_SEL));
    return eds.find((ed) => !ed.closest('[data-testid="subagent-tab-conversation"]')) || eds[0] || null;
  }

  function isLexicalEditor(ed) {
    if (!ed) return false;
    if (ed.getAttribute?.('data-lexical-editor') === 'true') return true;
    try {
      return Object.keys(ed).some((k) => k.startsWith('__lexical'));
    } catch {
      return false;
    }
  }

  function insertRefIntoComposer(localPath) {
    const editor = findMainComposerEditor();
    if (!editor) return false;
    const refText = /\s/.test(localPath) ? `"${localPath}" ` : `${localPath} `;
    try {
      editor.focus?.();
      let inserted = false;
      if (typeof document.execCommand === 'function') {
        inserted = Boolean(document.execCommand('insertText', false, refText));
      }
      if (!inserted) {
        editor.textContent = (editor.textContent || '') + refText;
      }
      if (!inserted || !isLexicalEditor(editor)) {
        editor.dispatchEvent(new Event('input', { bubbles: true }));
      }
      return true;
    } catch {
      return false;
    }
  }

  function execCopyFallback(text) {
    try {
      const ta = document.createElement('textarea');
      ta.value = text;
      ta.setAttribute('readonly', '');
      ta.style.position = 'fixed';
      ta.style.left = '-9999px';
      document.body?.appendChild(ta);
      ta.select();
      const ok = Boolean(document.execCommand && document.execCommand('copy'));
      ta.remove();
      return ok;
    } catch {
      return false;
    }
  }

  function showToast(msg, isErr = false) {
    if (typeof document === 'undefined' || !document.body) return;
    let toast = document.querySelector('.ag-cs-action-toast');
    if (!toast) {
      toast = document.createElement('div');
      toast.className = 'ag-cs-action-toast';
      toast.setAttribute('data-ag-no-i18n', '');
      document.body.appendChild(toast);
    }
    toast.textContent = String(msg || '');
    toast.classList.toggle('is-err', Boolean(isErr));
    toast.classList.add('is-show');
    clearTimeout(toast._t);
    toast._t = setTimeout(() => {
      toast.classList.remove('is-show');
    }, 2400);
  }

  function create(ctx) {
    let menuEl = null;
    let reqSeq = 0;
    const pendingReqs = new Map();

    if (typeof window !== 'undefined') {
      window.__agCsFileActionReply = (reqId, payload) => {
        const entry = pendingReqs.get(reqId);
        if (!entry) return;
        clearTimeout(entry.timer);
        pendingReqs.delete(reqId);
        entry.resolve(payload);
      };
    }

    const onOutsidePointer = (ev) => {
      if (menuEl && !menuEl.contains(ev.target)) closeMenu();
    };
    const onScrollOrBlur = () => closeMenu();

    function closeMenu() {
      if (menuEl) {
        menuEl.remove();
        menuEl = null;
        document.removeEventListener('pointerdown', onOutsidePointer, true);
        if (typeof window !== 'undefined' && typeof window.removeEventListener === 'function') {
          window.removeEventListener('resize', onScrollOrBlur);
          window.removeEventListener('blur', onScrollOrBlur);
        }
      }
    }

    function requestHostFileAction(type, extra = {}, timeoutMs = 4500) {
      const cfg = ctx.getCfg ? ctx.getCfg() : {};
      const bindingName = cfg.binding || '__agClaudeStyleSetting';
      const fn = typeof window !== 'undefined' ? window[bindingName] : null;
      if (typeof fn !== 'function') {
        return Promise.resolve({ ok: false, error: '宿主桥接未就绪' });
      }
      const reqId = `fa_${Date.now().toString(36)}_${++reqSeq}`;
      return new Promise((resolve) => {
        const timer = setTimeout(() => {
          pendingReqs.delete(reqId);
          resolve({ ok: false, error: '操作超时' });
        }, timeoutMs);
        pendingReqs.set(reqId, { resolve, timer });
        try {
          fn(JSON.stringify({ key: '__fileAction', value: { type, reqId, ...extra } }));
        } catch (err) {
          clearTimeout(timer);
          pendingReqs.delete(reqId);
          resolve({ ok: false, error: err?.message || '调用失败' });
        }
      });
    }

    function openMenu({ x, y, uri }) {
      closeMenu();
      const ui = ctx.getUi ? ctx.getUi() : {};
      const localPath = decodeFileUri(uri);
      const htmlFile = isHtmlPath(uri);
      const menu = document.createElement('div');
      menu.className = 'ag-cs-file-menu';
      menu.setAttribute('role', 'menu');
      menu.setAttribute('data-ag-no-i18n', '');
      menu.setAttribute('data-is-html', htmlFile ? '1' : '0');

      const items = [];
      if (htmlFile) {
        items.push({
          id: 'open-browser',
          icon: '🌐',
          label: ui.fileMenuOpenBrowser || '在默认浏览器中打开',
          run: async () => {
            const res = await requestHostFileAction('file.openBrowser', { uri });
            if (res && res.ok === false) showToast(res.error || (ui.fileMenuOpenFailed || '打开浏览器失败'), true);
          },
        });
      }

      items.push({
        id: 'reveal',
        icon: '📂',
        label: ui.fileMenuReveal || '在资源管理器中打开',
        run: async () => {
          const res = await requestHostFileAction('file.reveal', { uri });
          if (res && res.ok === false) showToast(res.error || (ui.fileMenuHostMissing || '打开资源管理器失败'), true);
        },
      });

      items.push({
        id: 'open-default',
        icon: '↗',
        label: htmlFile ? (ui.fileMenuOpenDefaultApp || '用默认应用打开') : (ui.fileMenuOpenFile || '打开文件'),
        run: async () => {
          const res = await requestHostFileAction('file.open', { uri });
          if (res && res.ok === false) showToast(res.error || (ui.fileMenuOpenFailed || '打开文件失败'), true);
        },
      });

      items.push({ separator: true });

      items.push({
        id: 'copy-file',
        icon: '📄',
        label: ui.fileMenuCopyFile || '复制文件',
        run: async () => {
          const res = await requestHostFileAction('file.copy', { uri });
          if (res && res.ok === false) {
            showToast(res.error || (ui.fileMenuHostMissing || '复制文件失败'), true);
          } else {
            showToast(ui.fileMenuCopiedFile || '已复制文件');
          }
        },
      });

      items.push({
        id: 'copy-path',
        icon: '🔗',
        label: ui.fileMenuCopyPath || '复制文件路径',
        run: async () => {
          try {
            if (typeof navigator !== 'undefined' && navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
              await navigator.clipboard.writeText(localPath);
            } else if (!execCopyFallback(localPath)) {
              throw new Error('copy failed');
            }
            showToast(ui.fileMenuCopiedPath || '已复制路径');
          } catch {
            if (execCopyFallback(localPath)) {
              showToast(ui.fileMenuCopiedPath || '已复制路径');
            } else {
              showToast(ui.fileMenuCopyFailed || '复制路径失败', true);
            }
          }
        },
      });

      items.push({
        id: 'attach',
        icon: '📎',
        label: ui.fileMenuAttach || '引用到输入框',
        run: () => {
          const ok = insertRefIntoComposer(localPath);
          showToast(ok ? (ui.fileMenuAttached || '已引用到输入框') : (ui.fileMenuNoComposer || '未找到输入框'), !ok);
        },
      });

      for (const item of items) {
        if (item.separator) {
          const sep = document.createElement('div');
          sep.className = 'ag-cs-file-menu-sep';
          menu.appendChild(sep);
          continue;
        }
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'ag-cs-file-menu-item';
        btn.setAttribute('data-file-action', item.id);
        const icEl = document.createElement('span');
        icEl.className = 'ag-cs-file-menu-ic';
        icEl.textContent = item.icon;
        const lblEl = document.createElement('span');
        lblEl.className = 'ag-cs-file-menu-label';
        lblEl.textContent = item.label;
        btn.appendChild(icEl);
        btn.appendChild(lblEl);
        btn.addEventListener('click', (ev) => {
          ev.stopPropagation();
          closeMenu();
          void item.run();
        });
        menu.appendChild(btn);
      }

      document.body?.appendChild(menu);
      const vw = typeof window !== 'undefined' ? window.innerWidth || 1200 : 1200;
      const vh = typeof window !== 'undefined' ? window.innerHeight || 800 : 800;
      const estH = Math.min(280, items.length * 32 + 18);
      const left = Math.max(8, Math.min(x, vw - 224));
      const top = Math.max(8, Math.min(y, vh - estH));
      menu.style.left = `${left}px`;
      menu.style.top = `${top}px`;
      menuEl = menu;
      document.addEventListener('pointerdown', onOutsidePointer, true);
      if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
        window.addEventListener('resize', onScrollOrBlur);
        window.addEventListener('blur', onScrollOrBlur);
      }
    }

    const onContextMenu = (ev) => {
      if (ctx.isDestroyed && ctx.isDestroyed()) return;
      const cfg = ctx.getCfg ? ctx.getCfg() : {};
      if (cfg.fileContextMenu === false) return;
      const hit = extractFileUriFromTarget(ev?.target);
      if (hit && hit.uri) {
        if (typeof ev.preventDefault === 'function') ev.preventDefault();
        if (typeof ev.stopPropagation === 'function') ev.stopPropagation();
        if (typeof ev.stopImmediatePropagation === 'function') ev.stopImmediatePropagation();
        openMenu({ x: ev.clientX || 0, y: ev.clientY || 0, uri: hit.uri });
      }
    };

    if (typeof document !== 'undefined' && typeof document.addEventListener === 'function') {
      document.addEventListener('contextmenu', onContextMenu, true);
    }

    return {
      sync() {},
      onEscape() {
        closeMenu();
      },
      destroy() {
        closeMenu();
        if (typeof document !== 'undefined' && typeof document.removeEventListener === 'function') {
          document.removeEventListener('contextmenu', onContextMenu, true);
        }
        for (const entry of pendingReqs.values()) {
          clearTimeout(entry.timer);
          try { entry.resolve({ ok: false, error: 'destroyed' }); } catch {}
        }
        pendingReqs.clear();
        if (typeof window !== 'undefined' && '__agCsFileActionReply' in window) {
          try { delete window.__agCsFileActionReply; } catch { window.__agCsFileActionReply = undefined; }
        }
        if (typeof document !== 'undefined' && document.querySelectorAll) {
          try {
            document.querySelectorAll('.ag-cs-action-toast, .ag-cs-file-menu').forEach((el) => {
              if (el._t) clearTimeout(el._t);
              el.remove();
            });
          } catch {}
        }
      },
    };
  }

  return {
    create,
    decodeFileUri,
    toFileUri,
    isHtmlPath,
    extractFileUriFromTarget,
  };
});
