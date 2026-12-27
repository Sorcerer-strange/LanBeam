(function () {
  "use strict";

  const TOKEN = window.__LANBEAM_TOKEN__ || "";
  const state = {
    self: null,
    interfaces: [],
    peers: [],
    transfers: [],
    messages: [],
    settings: null,
    selectedPeerId: "all",
    transferFilter: "all",
    unreadByPeer: {}
  };

  const els = {
    selfName: document.getElementById("self-name"),
    selfNet: document.getElementById("self-net"),
    peerCount: document.getElementById("peer-count"),
    peerList: document.getElementById("peer-list"),
    targetHeading: document.getElementById("target-heading"),
    targetSub: document.getElementById("target-sub"),
    engineBadge: document.getElementById("engine-badge"),
    dropzone: document.getElementById("dropzone"),
    dropzoneTitle: document.getElementById("dropzone-title"),
    savePathText: document.getElementById("save-path-text"),
    transferSummary: document.getElementById("transfer-summary"),
    transferList: document.getElementById("transfer-list"),
    cntAll: document.getElementById("cnt-all"),
    cntActive: document.getElementById("cnt-active"),
    cntCompleted: document.getElementById("cnt-completed"),
    chatHeading: document.getElementById("chat-heading"),
    chatSub: document.getElementById("chat-sub"),
    chatMessages: document.getElementById("chat-messages"),
    chatForm: document.getElementById("chat-form"),
    chatInput: document.getElementById("chat-input"),
    toastRegion: document.getElementById("toast-region"),
    srStatus: document.getElementById("sr-status"),
    publicBanner: document.getElementById("public-net-banner"),
    publicText: document.getElementById("public-net-text"),
    dlgSettings: document.getElementById("dlg-settings"),
    dlgConnect: document.getElementById("dlg-connect-ip"),
    dlgShare: document.getElementById("dlg-share")
  };

  async function apiGet(url) {
    const res = await fetch(url, { cache: "no-store" });
    const data = await res.json();
    if (!res.ok || data.ok === false) throw new Error(data.error || "Request failed");
    return data;
  }

  async function apiPost(url, body) {
    const res = await fetch(url, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "X-LanBeam-Token": TOKEN
      },
      body: JSON.stringify(body || {})
    });
    const data = await res.json();
    if (!res.ok || data.ok === false) throw new Error(data.error || "Request failed");
    return data;
  }

  function escapeHtml(s) {
    return String(s || "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function formatBytes(bytes) {
    const n = Number(bytes || 0);
    if (n < 1024) return n + " B";
    if (n < 1024 * 1024) return (n / 1024).toFixed(1) + " KB";
    if (n < 1024 * 1024 * 1024) return (n / (1024 * 1024)).toFixed(1) + " MB";
    return (n / (1024 * 1024 * 1024)).toFixed(2) + " GB";
  }

  function formatSpeed(mbps) {
    const m = Number(mbps || 0);
    const mbs = m / 8;
    if (m >= 1000) return (m / 1000).toFixed(2) + " Gbps (" + mbs.toFixed(1) + " MB/s)";
    return m.toFixed(1) + " Mbps (" + mbs.toFixed(1) + " MB/s)";
  }

  function formatLinkBadge(speedMbps, linkType) {
    const t = linkType || "LAN";
    if (!speedMbps || speedMbps <= 0) return t;
    if (speedMbps >= 1000) return (speedMbps / 1000).toFixed(speedMbps % 1000 === 0 ? 0 : 1) + " Gbps " + t;
    return speedMbps + " Mbps " + t;
  }

  function formatEta(sec) {
    const s = Math.ceil(Number(sec || 0));
    if (s <= 0) return "";
    if (s < 60) return s + "s left";
    const m = Math.floor(s / 60);
    const r = s % 60;
    return m + "m " + r + "s left";
  }

  function formatTime(ms) {
    if (!ms) return "";
    return new Date(ms).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  }

  function announce(text) {
    if (typeof document.ariaNotify === "function") {
      try { document.ariaNotify(text); return; } catch (_) {}
    }
    if (els.srStatus) els.srStatus.textContent = text;
  }

  function showToast(message, variant) {
    const toast = document.createElement("div");
    toast.className = "toast-item" + (variant ? " toast-" + variant : "");
    toast.setAttribute("popover", "manual");

    const span = document.createElement("span");
    span.textContent = message;

    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "icon-btn";
    btn.textContent = "\u00d7";
    btn.setAttribute("aria-label", "Close notification");
    btn.addEventListener("click", function () { hideToast(toast); });

    toast.appendChild(span);
    toast.appendChild(btn);
    els.toastRegion.appendChild(toast);

    if (typeof toast.showPopover === "function") {
      try { toast.showPopover(); } catch (_) {}
    } else {
      toast.style.display = "flex";
    }
    announce(message);

    let timer = setTimeout(function () {
      if (!toast.contains(document.activeElement)) hideToast(toast);
    }, 4500);

    toast.addEventListener("focusout", function () {
      clearTimeout(timer);
      timer = setTimeout(function () { hideToast(toast); }, 2500);
    });
  }

  function hideToast(toast) {
    if (!toast.parentNode) return;
    if (typeof toast.hidePopover === "function") {
      try { toast.hidePopover(); } catch (_) {}
    }
    toast.remove();
  }

  // Copy button controller (Invoker Commands + Fallback)
  const copyTimers = new WeakMap();
  let lastCopyMessage = "";

  function reportCopy(button, ok) {
    const tip = button.nextElementSibling;
    clearTimeout(copyTimers.get(button));
    button.removeAttribute("data-copied");
    button.removeAttribute("data-failed");
    let message = ok ? "Copied" : "Copy failed";
    if (message === lastCopyMessage) message += "\u00A0";
    lastCopyMessage = message;
    if (tip) tip.textContent = "";
    void button.offsetWidth;
    button.setAttribute(ok ? "data-copied" : "data-failed", "");
    if (tip) requestAnimationFrame(function () { tip.textContent = message; });
    copyTimers.set(button, setTimeout(function () {
      button.removeAttribute("data-copied");
      button.removeAttribute("data-failed");
      if (tip) tip.textContent = "";
    }, 2000));
  }

  async function executeCopy(button, target) {
    if (!target) return;
    const text = target.matches("input, textarea") ? target.value : target.innerText.trim();
    if (!text) return;
    try {
      await navigator.clipboard.writeText(text);
      reportCopy(button, true);
    } catch (_) {
      reportCopy(button, false);
    }
  }

  if ("CommandEvent" in window) {
    document.addEventListener("command", function (event) {
      if (event.command === "--copy") {
        executeCopy(event.source, event.target);
      }
    }, true);
  } else {
    document.addEventListener("click", function (event) {
      const btn = event.target.closest('button[command="--copy"]');
      if (btn) {
        const target = document.getElementById(btn.getAttribute("commandfor"));
        executeCopy(btn, target);
        return;
      }
      const modalTrigger = event.target.closest("button[command][commandfor]");
      if (modalTrigger && !("commandForElement" in HTMLButtonElement.prototype)) {
        const cmd = modalTrigger.getAttribute("command");
        const dlg = document.getElementById(modalTrigger.getAttribute("commandfor"));
        if (dlg && typeof dlg.showModal === "function") {
          if (cmd === "show-modal") dlg.showModal();
          else if (cmd === "close") dlg.close("cancel");
        }
      }
    });
  }

  function createCopyControl(targetId, label) {
    const wrap = document.createElement("span");
    wrap.className = "copy";

    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "copy-button";
    btn.setAttribute("command", "--copy");
    btn.setAttribute("commandfor", targetId);
    btn.setAttribute("aria-label", label);
    btn.innerHTML =
      '<svg class="icon-copy" viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg>' +
      '<svg class="icon-check" viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2.5" aria-hidden="true"><polyline points="20 6 9 17 4 12"/></svg>';

    const tip = document.createElement("span");
    tip.className = "tip";
    tip.setAttribute("role", "status");

    wrap.appendChild(btn);
    wrap.appendChild(tip);
    return wrap;
  }

  // Roving tabindex fallback for toolbar & tablist when focusgroup is unavailable
  function installFocusgroupFallback() {
    if ("focusGroup" in HTMLElement.prototype) return;
    document.querySelectorAll('[focusgroup]').forEach(function (group) {
      const items = Array.from(group.querySelectorAll("button"));
      if (items.length === 0) return;
      items.forEach(function (b, idx) {
        b.tabIndex = b.hasAttribute("focusgroupstart") || idx === 0 ? 0 : -1;
      });
      group.addEventListener("focusin", function (e) {
        if (items.indexOf(e.target) >= 0) {
          items.forEach(function (b) { b.tabIndex = b === e.target ? 0 : -1; });
        }
      });
      group.addEventListener("keydown", function (e) {
        const idx = items.indexOf(document.activeElement);
        if (idx < 0) return;
        let next = -1;
        if (e.key === "ArrowRight") next = (idx + 1) % items.length;
        else if (e.key === "ArrowLeft") next = (idx - 1 + items.length) % items.length;
        else if (e.key === "Home") next = 0;
        else if (e.key === "End") next = items.length - 1;
        if (next >= 0) {
          e.preventDefault();
          items[next].focus();
          if (group.getAttribute("focusgroup").indexOf("tablist") >= 0) {
            items[next].click();
          }
        }
      });
    });
  }

  function getSelectedPeer() {
    if (!state.selectedPeerId || state.selectedPeerId === "all") return null;
    return state.peers.find(function (p) { return p.Id === state.selectedPeerId; }) || null;
  }

  function renderSelf() {
    if (!state.self) return;
    els.selfName.textContent = state.self.Name || "This PC";
    const ipText = (state.self.Ips && state.self.Ips.length > 0) ? state.self.Ips[0] : "127.0.0.1";
    const linkText = formatLinkBadge(state.self.LinkSpeedMbps, state.self.LinkType);
    els.selfNet.textContent = ipText + " \u2022 " + linkText;

    if (state.settings) {
      els.engineBadge.textContent = (state.settings.ParallelStreams || 4) + " TCP Streams";
      els.savePathText.textContent = state.settings.DownloadDir || "";
      els.savePathText.title = state.settings.DownloadDir || "";
    }
  }

  function renderPeers() {
    const onlinePeers = state.peers.filter(function (p) { return p.Online; });
    els.peerCount.textContent = onlinePeers.length === 0
      ? "Searching LAN..."
      : onlinePeers.length + (onlinePeers.length === 1 ? " PC online" : " PCs online");

    if (state.selectedPeerId === "all" && onlinePeers.length === 1 && !state._userChoseAll) {
      state.selectedPeerId = onlinePeers[0].Id;
    }

    const frag = document.createDocumentFragment();

    const allBtn = document.createElement("button");
    allBtn.type = "button";
    allBtn.className = "peer-card" + (state.selectedPeerId === "all" ? " active" : "");
    allBtn.setAttribute("role", "option");
    allBtn.setAttribute("aria-selected", String(state.selectedPeerId === "all"));
    allBtn.innerHTML =
      '<div class="peer-avatar" aria-hidden="true">ALL</div>' +
      '<div class="peer-info">' +
      '  <div class="peer-name-row"><span class="peer-name">All PCs (Broadcast)</span></div>' +
      '  <div class="peer-sub">Group chat across LAN</div>' +
      '</div>';
    allBtn.addEventListener("click", function () {
      state._userChoseAll = true;
      state.selectedPeerId = "all";
      state.unreadByPeer["all"] = 0;
      renderAll();
    });
    frag.appendChild(allBtn);

    state.peers.forEach(function (peer) {
      const card = document.createElement("div");
      card.className = "peer-card" + (state.selectedPeerId === peer.Id ? " active" : "");
      card.setAttribute("role", "option");
      card.setAttribute("aria-selected", String(state.selectedPeerId === peer.Id));
      card.tabIndex = 0;

      const initials = (peer.Name || "PC").slice(0, 2).toUpperCase();
      const unread = state.unreadByPeer[peer.Id] ? '<span class="peer-badge tabular">' + state.unreadByPeer[peer.Id] + '</span>' : "";
      const modeTag = peer.Online
        ? '<span class="peer-mode-tag">' + (peer.DiscoveryMode === "tcp" ? "TCP" : "LAN") + '</span>'
        : "";
      const linkText = peer.Online
        ? escapeHtml(peer.PrimaryIp + " \u2022 " + formatLinkBadge(peer.LinkSpeedMbps, peer.LinkType))
        : escapeHtml((peer.PrimaryIp || "") + " \u2022 Offline");

      card.innerHTML =
        '<div class="peer-avatar" aria-hidden="true">' + escapeHtml(initials) + '</div>' +
        '<div class="peer-info">' +
        '  <div class="peer-name-row">' +
        '    <span class="status-dot ' + (peer.Online ? "online" : "") + '" aria-hidden="true"></span>' +
        '    <span class="peer-name">' + escapeHtml(peer.Name) + '</span>' +
        modeTag +
        unread +
        '  </div>' +
        '  <div class="peer-sub tabular">' + linkText + '</div>' +
        '</div>';

      if (!peer.Online && peer.PrimaryIp) {
        const retryBtn = document.createElement("button");
        retryBtn.type = "button";
        retryBtn.className = "peer-retry-btn";
        retryBtn.textContent = "Retry";
        retryBtn.addEventListener("click", async function (e) {
          e.stopPropagation();
          retryBtn.textContent = "...";
          try {
            await apiPost("/api/peer/connect", { ip: peer.PrimaryIp, port: peer.ControlPort || 48720 });
            const fresh = await apiGet("/api/state");
            state.peers = fresh.peers || [];
            renderPeers();
            showToast("Reconnected to " + peer.Name, "success");
          } catch (err) {
            retryBtn.textContent = "Retry";
            showToast(peer.Name + " did not respond: " + err.message, "error");
          }
        });
        card.appendChild(retryBtn);
      }

      const selectPeer = function () {
        state._userChoseAll = false;
        state.selectedPeerId = peer.Id;
        state.unreadByPeer[peer.Id] = 0;
        renderAll();
      };
      card.addEventListener("click", selectPeer);
      card.addEventListener("keydown", function (e) {
        if (e.key === "Enter" || e.key === " ") {
          e.preventDefault();
          selectPeer();
        }
      });
      frag.appendChild(card);
    });

    els.peerList.innerHTML = "";
    els.peerList.appendChild(frag);
    renderTargetHeader();
  }

  function renderTargetHeader() {
    const peer = getSelectedPeer();
    if (peer) {
      els.targetHeading.textContent = "Send to " + peer.Name;
      els.targetSub.textContent = peer.Online
        ? peer.PrimaryIp + " \u2022 " + formatLinkBadge(peer.LinkSpeedMbps, peer.LinkType)
        : (peer.PrimaryIp || "Unknown IP") + " \u2022 Offline (click Retry on device)";
      els.dropzoneTitle.textContent = "Drop files here to send to " + peer.Name;
      els.chatHeading.textContent = "Chat with " + peer.Name;
      els.chatSub.textContent = "Direct LAN messages";
    } else {
      els.targetHeading.textContent = "File Transfer";
      els.targetSub.textContent = "Pick a PC on the left to send files at max LAN speed";
      els.dropzoneTitle.textContent = "Select a PC on the left, then drop files here";
      els.chatHeading.textContent = "All-LAN Broadcast";
      els.chatSub.textContent = "Broadcast messages to every connected PC";
    }
  }

  function isActiveStatus(s) {
    return s === "transferring" || s === "pending_accept" || s === "waiting_peer" || s === "verifying";
  }

  function renderTransfers() {
    const all = state.transfers || [];
    const active = all.filter(function (t) { return isActiveStatus(t.Status); });
    const completed = all.filter(function (t) { return t.Status === "completed"; });

    els.cntAll.textContent = all.length;
    els.cntActive.textContent = active.length;
    els.cntCompleted.textContent = completed.length;

    els.transferSummary.textContent = active.length > 0
      ? active.length + " active"
      : (all.length === 0 ? "No transfers" : all.length + " total");

    const filtered = state.transferFilter === "active"
      ? active
      : (state.transferFilter === "completed" ? completed : all);

    if (filtered.length === 0) {
      els.transferList.innerHTML =
        '<div class="empty-state">' +
        '  <div class="empty-state-icon" aria-hidden="true">' +
        '    <svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2"><path d="M4 9h14l-3.5-3.5M20 15H6l3.5 3.5"/></svg>' +
        '  </div>' +
        '  <strong>' + (state.transferFilter === "all" ? "Ready to transfer" : "No " + state.transferFilter + " transfers") + '</strong>' +
        '  <p>Select a connected PC and drop files or use Send Files / Send Folder above.</p>' +
        '</div>';
      return;
    }

    const frag = document.createDocumentFragment();
    filtered.forEach(function (job) {
      const card = document.createElement("article");
      card.className = "transfer-card";

      const fileCount = job.Files ? job.Files.length : 0;
      const firstFile = fileCount > 0 ? job.Files[0].RelativePath : "Files";
      const title = fileCount > 1 ? firstFile + " + " + (fileCount - 1) + " more" : firstFile;
      const dirLabel = job.Direction === "send" ? "Sending to " + job.PeerName : "Receiving from " + job.PeerName;
      const pct = job.TotalBytes > 0 ? Math.min(100, Math.round((job.BytesTransferred / job.TotalBytes) * 100)) : (job.Status === "completed" ? 100 : 0);

      let chipClass = "active";
      let chipLabel = "Transferring";
      if (job.Status === "pending_accept") { chipClass = "pending"; chipLabel = "Incoming Request"; }
      else if (job.Status === "waiting_peer") { chipClass = "pending"; chipLabel = "Waiting for Accept"; }
      else if (job.Status === "verifying") { chipClass = "active"; chipLabel = "Verifying SHA-256"; }
      else if (job.Status === "completed") { chipClass = "done"; chipLabel = "Completed"; }
      else if (job.Status === "declined") { chipClass = "error"; chipLabel = "Declined"; }
      else if (job.Status === "cancelled") { chipClass = "error"; chipLabel = "Cancelled"; }
      else if (job.Status === "failed") { chipClass = "error"; chipLabel = "Failed"; }

      let speedText = "";
      if (job.Status === "transferring") {
        speedText = '<span class="speed-readout tabular">' + formatSpeed(job.CurrentMbps) + '</span>' +
          (job.EtaSeconds > 0 ? " \u2022 " + formatEta(job.EtaSeconds) : "");
      } else if (job.Status === "completed") {
        speedText = '<span class="speed-readout tabular">Avg ' + formatSpeed(job.AverageMbps) + '</span>' +
          (job.PeakMbps > 0 ? " \u2022 Peak " + job.PeakMbps.toFixed(1) + " Mbps" : "");
      } else if (job.Error) {
        speedText = '<span style="color:var(--danger)">' + escapeHtml(job.Error) + '</span>';
      }

      const headerEl = document.createElement("header");
      headerEl.innerHTML =
        '<div class="transfer-title-wrap">' +
        '  <div class="transfer-name" title="' + escapeHtml(title) + '">' + escapeHtml(title) + '</div>' +
        '  <div class="transfer-meta tabular">' + escapeHtml(dirLabel) + ' \u2022 ' + formatBytes(job.TotalBytes) + ' \u2022 ' + job.Streams + ' stream(s)</div>' +
        '</div>' +
        '<span class="status-chip ' + chipClass + '">' + chipLabel + '</span>';

      const prog = document.createElement("progress");
      prog.setAttribute("aria-label", "Transfer progress for " + title);
      if (job.Status !== "waiting_peer" && job.Status !== "verifying") {
        prog.max = Math.max(1, job.TotalBytes);
        prog.value = job.Status === "completed" ? prog.max : Math.min(job.BytesTransferred, prog.max);
      }
      if (job.Status === "completed") prog.classList.add("done");

      const statsDiv = document.createElement("div");
      statsDiv.className = "transfer-stats tabular";
      statsDiv.innerHTML =
        '<span>' + formatBytes(job.BytesTransferred) + ' / ' + formatBytes(job.TotalBytes) + ' (' + pct + '%)</span>' +
        '<span>' + speedText + '</span>';

      card.appendChild(headerEl);
      card.appendChild(prog);
      card.appendChild(statsDiv);

      const footer = document.createElement("footer");
      if (job.Direction === "receive" && job.Status === "pending_accept") {
        const acc = document.createElement("button");
        acc.type = "button";
        acc.className = "btn btn-sm btn-success";
        acc.textContent = "Accept & Receive";
        acc.addEventListener("click", function () {
          apiPost("/api/transfer/accept", { transferId: job.Id }).catch(function (e) { showToast(e.message, "error"); });
        });

        const dec = document.createElement("button");
        dec.type = "button";
        dec.className = "btn btn-sm btn-danger-outline";
        dec.textContent = "Decline";
        dec.addEventListener("click", function () {
          apiPost("/api/transfer/decline", { transferId: job.Id }).catch(function (e) { showToast(e.message, "error"); });
        });

        footer.appendChild(acc);
        footer.appendChild(dec);
      } else if (job.Status === "transferring" || job.Status === "waiting_peer") {
        const cancelBtn = document.createElement("button");
        cancelBtn.type = "button";
        cancelBtn.className = "btn btn-sm btn-danger-outline";
        cancelBtn.textContent = "Cancel";
        cancelBtn.addEventListener("click", function () {
          apiPost("/api/transfer/cancel", { transferId: job.Id }).catch(function (e) { showToast(e.message, "error"); });
        });
        footer.appendChild(cancelBtn);
      } else if (job.Direction === "receive" && job.Status === "completed") {
        const openBtn = document.createElement("button");
        openBtn.type = "button";
        openBtn.className = "btn btn-sm btn-secondary";
        openBtn.textContent = "Show in Folder";
        openBtn.addEventListener("click", function () {
          const targetPath = (job.Files && job.Files.length === 1 && job.Files[0].LocalPath) ? job.Files[0].LocalPath : job.SaveDir;
          const selectFile = !!(job.Files && job.Files.length === 1 && job.Files[0].LocalPath);
          apiPost("/api/open-folder", { path: targetPath, select: selectFile }).catch(function () {});
        });
        footer.appendChild(openBtn);
      }

      if (footer.childNodes.length > 0) card.appendChild(footer);
      frag.appendChild(card);
    });

    els.transferList.innerHTML = "";
    els.transferList.appendChild(frag);
  }

  function renderMessages() {
    const peer = getSelectedPeer();
    const filtered = state.messages.filter(function (m) {
      if (!peer) return m.Channel === "broadcast" || m.PeerId === "all";
      return (m.Channel === "direct" && (m.PeerId === peer.Id || m.SenderId === peer.Id)) ||
        (m.Channel === "broadcast");
    });

    if (filtered.length === 0) {
      els.chatMessages.innerHTML =
        '<div class="empty-state">' +
        '  <div class="empty-state-icon" aria-hidden="true">' +
        '    <svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2"><path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"/></svg>' +
        '  </div>' +
        '  <strong>No messages yet</strong>' +
        '  <p>Send text, links, or click Send Clipboard to share instantly across LAN.</p>' +
        '</div>';
      return;
    }

    const frag = document.createDocumentFragment();
    filtered.forEach(function (m, idx) {
      const bubble = document.createElement("div");
      bubble.className = "msg-bubble" + (m.Outgoing ? " outgoing" : "");

      const msgBodyId = "msg-body-" + (m.Id || idx);
      const tag = m.Channel === "broadcast" && peer ? " [All]" : "";

      const head = document.createElement("div");
      head.className = "msg-header";
      head.innerHTML =
        '<span class="msg-sender">' + escapeHtml(m.Outgoing ? "You" + tag : m.SenderName + tag) + '</span>' +
        '<span class="tabular">' + escapeHtml(formatTime(m.TimestampMs)) + '</span>';
      head.appendChild(createCopyControl(msgBodyId, "Copy message from " + (m.Outgoing ? "You" : m.SenderName)));

      const body = document.createElement("div");
      body.className = "msg-body";
      body.id = msgBodyId;
      body.textContent = m.Text;

      bubble.appendChild(head);
      bubble.appendChild(body);
      frag.appendChild(bubble);
    });

    els.chatMessages.innerHTML = "";
    els.chatMessages.appendChild(frag);
    els.chatMessages.scrollTop = els.chatMessages.scrollHeight;
  }

  function renderAll() {
    renderSelf();
    renderPeers();
    renderTransfers();
    renderMessages();
  }

  async function sendSelectedPaths(paths) {
    const peer = getSelectedPeer();
    if (!peer) return showToast("Select a destination PC on the left first.", "error");
    if (!paths || paths.length === 0) return;
    try {
      await apiPost("/api/send", { peerId: peer.Id, paths: paths });
      showToast("Transfer started to " + peer.Name, "success");
    } catch (e) {
      showToast(e.message, "error");
    }
  }

  async function sendDroppedFiles(fileList) {
    const peer = getSelectedPeer();
    if (!peer) return showToast("Select a destination PC on the left first.", "error");
    for (let i = 0; i < fileList.length; i++) {
      const f = fileList[i];
      const name = f.webkitRelativePath || f.name;
      try {
        const res = await fetch("/api/send-upload?peerId=" + encodeURIComponent(peer.Id) + "&filename=" + encodeURIComponent(name), {
          method: "POST",
          headers: { "X-LanBeam-Token": TOKEN },
          body: f
        });
        const data = await res.json();
        if (!res.ok || data.ok === false) throw new Error(data.error || "Upload failed");
      } catch (e) {
        showToast("Failed to send " + name + ": " + e.message, "error");
      }
    }
  }

  function upsertTransfer(job) {
    const idx = state.transfers.findIndex(function (t) { return t.Id === job.Id; });
    const prevStatus = idx >= 0 ? state.transfers[idx].Status : "";
    if (idx >= 0) state.transfers[idx] = job;
    else state.transfers.unshift(job);

    if (prevStatus !== job.Status) {
      if (job.Direction === "receive" && job.Status === "pending_accept") {
        showToast(job.PeerName + " wants to send " + job.Files.length + " file(s) (" + formatBytes(job.TotalBytes) + ").");
      } else if (job.Status === "completed") {
        showToast("Transfer complete (" + formatSpeed(job.AverageMbps) + ").", "success");
      } else if (job.Status === "failed") {
        showToast("Transfer failed: " + (job.Error || "Network error"), "error");
      }
    }
    renderTransfers();
  }

  function connectSse() {
    const es = new EventSource("/api/events");
    es.addEventListener("peers", function (ev) {
      try {
        state.peers = JSON.parse(ev.data) || [];
        renderPeers();
      } catch (_) {}
    });
    es.addEventListener("transfer", function (ev) {
      try {
        upsertTransfer(JSON.parse(ev.data));
      } catch (_) {}
    });
    es.addEventListener("chat", function (ev) {
      try {
        const msg = JSON.parse(ev.data);
        if (!state.messages.some(function (m) { return m.Id === msg.Id; })) {
          state.messages.push(msg);
          if (!msg.Outgoing) {
            const key = msg.Channel === "broadcast" ? "all" : msg.SenderId;
            if (state.selectedPeerId !== key && !(msg.Channel === "broadcast" && state.selectedPeerId !== "all")) {
              state.unreadByPeer[key] = (state.unreadByPeer[key] || 0) + 1;
              renderPeers();
            }
          }
          renderMessages();
        }
      } catch (_) {}
    });
    es.onerror = function () {
      es.close();
      setTimeout(connectSse, 1500);
    };
  }

  async function runDiagnosticsCheck() {
    try {
      const res = await apiGet("/api/diagnostics");
      const diag = res.diagnostics;
      if (diag && diag.hasPublicProfile && !sessionStorage.getItem("lanbeam_banner_dismissed")) {
        const adapters = (diag.publicAdapters || []).join(", ");
        els.publicText.innerHTML = "Network <strong>" + escapeHtml(adapters || "LAN") + "</strong> is set to Public. Auto-recovery TCP is active; click <strong>Allow Firewall</strong> if another PC cannot reach you.";
        els.publicBanner.hidden = false;
      }
    } catch (_) {}
  }

  function populateSettingsDialog() {
    if (!state.settings) return;
    document.getElementById("inp-device-name").value = state.settings.DeviceName || "";
    document.getElementById("inp-streams").value = String(state.settings.ParallelStreams || 4);
    document.getElementById("inp-download-dir").value = state.settings.DownloadDir || "";
    document.getElementById("chk-auto-accept").checked = !!state.settings.AutoAccept;
    document.getElementById("chk-verify-sha").checked = !!state.settings.VerifySha256;
    document.getElementById("chk-web-guest").checked = !!state.settings.AllowWebGuest;
  }

  function populateShareDialog() {
    const list = document.getElementById("share-urls-list");
    list.innerHTML = "";
    const ips = (state.self && state.self.Ips && state.self.Ips.length > 0) ? state.self.Ips : ["127.0.0.1"];
    const port = (state.settings && state.settings.ControlPort) ? state.settings.ControlPort : 48720;

    ips.forEach(function (ip, idx) {
      const url = "http://" + ip + ":" + port;
      const urlId = "share-url-" + idx;
      const row = document.createElement("div");
      row.className = "share-url-row";

      const code = document.createElement("code");
      code.id = urlId;
      code.textContent = url;

      row.appendChild(code);
      row.appendChild(createCopyControl(urlId, "Copy share URL " + url));
      list.appendChild(row);
    });
  }

  async function init() {
    installFocusgroupFallback();
    try {
      const data = await apiGet("/api/state");
      state.self = data.self;
      state.interfaces = data.interfaces || [];
      state.peers = data.peers || [];
      state.transfers = data.transfers || [];
      state.messages = data.messages || [];
      state.settings = data.settings;
      renderAll();
    } catch (e) {
      showToast("Failed to connect to LanBeam engine: " + e.message, "error");
    }
    connectSse();
    runDiagnosticsCheck();
  }

  // Tab switching
  const filterTabs = Array.from(document.querySelectorAll('.tablist button[data-filter]'));
  filterTabs.forEach(function (tab) {
    tab.addEventListener("click", function () {
      state.transferFilter = tab.getAttribute("data-filter") || "all";
      filterTabs.forEach(function (t) {
        const active = t === tab;
        t.setAttribute("aria-selected", String(active));
        t.toggleAttribute("focusgroupstart", active);
      });
      els.transferList.setAttribute("aria-labelledby", tab.id);
      renderTransfers();
    });
  });

  // File & folder actions
  document.getElementById("btn-send-files").addEventListener("click", async function () {
    const peer = getSelectedPeer();
    if (!peer) return showToast("Select a PC on the left first.", "error");
    try {
      const res = await apiPost("/api/pick-files", {});
      if (!res.cancelled && res.paths && res.paths.length > 0) await sendSelectedPaths(res.paths);
    } catch (e) {
      showToast(e.message, "error");
    }
  });

  document.getElementById("btn-send-folder").addEventListener("click", async function () {
    const peer = getSelectedPeer();
    if (!peer) return showToast("Select a PC on the left first.", "error");
    try {
      const res = await apiPost("/api/pick-folder", {});
      if (!res.cancelled && res.path) await sendSelectedPaths([res.path]);
    } catch (e) {
      showToast(e.message, "error");
    }
  });

  document.getElementById("btn-open-downloads").addEventListener("click", function () {
    apiPost("/api/open-folder", { path: state.settings ? state.settings.DownloadDir : "", select: false }).catch(function () {});
  });

  document.getElementById("btn-change-downloads").addEventListener("click", async function () {
    try {
      const res = await apiPost("/api/pick-save-dir", {});
      if (!res.cancelled && res.downloadDir) {
        state.settings.DownloadDir = res.downloadDir;
        renderSelf();
        showToast("Download folder updated.", "success");
      }
    } catch (e) {
      showToast(e.message, "error");
    }
  });

  document.getElementById("btn-refresh-peers").addEventListener("click", function () {
    apiPost("/api/peer/refresh", {}).then(function () {
      showToast("Scanning LAN & ARP neighbors...");
    }).catch(function () {});
  });

  async function triggerFirewall() {
    try {
      const res = await apiPost("/api/firewall", {});
      showToast(res.message || "Firewall rules added.", "success");
      els.publicBanner.hidden = true;
    } catch (e) {
      showToast("Firewall setup cancelled or failed: " + e.message, "error");
    }
  }

  document.getElementById("btn-firewall").addEventListener("click", triggerFirewall);
  document.getElementById("btn-banner-firewall").addEventListener("click", triggerFirewall);
  document.getElementById("btn-dismiss-banner").addEventListener("click", function () {
    sessionStorage.setItem("lanbeam_banner_dismissed", "1");
    els.publicBanner.hidden = true;
  });

  // Drag & Drop
  ["dragenter", "dragover"].forEach(function (evName) {
    els.dropzone.addEventListener(evName, function (e) {
      e.preventDefault();
      e.stopPropagation();
      els.dropzone.classList.add("dragover");
    });
  });

  ["dragleave", "drop"].forEach(function (evName) {
    els.dropzone.addEventListener(evName, function (e) {
      e.preventDefault();
      e.stopPropagation();
      els.dropzone.classList.remove("dragover");
    });
  });

  els.dropzone.addEventListener("drop", function (e) {
    if (e.dataTransfer && e.dataTransfer.files && e.dataTransfer.files.length > 0) {
      sendDroppedFiles(e.dataTransfer.files);
    }
  });

  // Chat
  els.chatForm.addEventListener("submit", async function (e) {
    e.preventDefault();
    const text = els.chatInput.value.trim();
    if (!text) return;
    const peer = getSelectedPeer();
    try {
      await apiPost("/api/chat/send", {
        peerId: peer ? peer.Id : "all",
        channel: peer ? "direct" : "broadcast",
        text: text
      });
      els.chatInput.value = "";
    } catch (err) {
      showToast(err.message, "error");
    }
  });

  els.chatInput.addEventListener("keydown", function (e) {
    if (e.key === "Enter" && !e.shiftKey && !e.isComposing) {
      e.preventDefault();
      els.chatForm.requestSubmit();
    }
  });

  document.getElementById("btn-send-clipboard").addEventListener("click", async function () {
    const peer = getSelectedPeer();
    try {
      await apiPost("/api/chat/clipboard", {
        peerId: peer ? peer.Id : "all",
        channel: peer ? "direct" : "broadcast"
      });
      showToast("Clipboard text sent.", "success");
    } catch (e) {
      showToast(e.message, "error");
    }
  });

  // Modals: populate before open & reset returnValue on close
  document.getElementById("btn-settings").addEventListener("click", populateSettingsDialog);
  document.getElementById("btn-share-link").addEventListener("click", populateShareDialog);
  document.getElementById("btn-connect-ip").addEventListener("click", function () {
    document.getElementById("inp-peer-ip").value = "";
  });

  [els.dlgSettings, els.dlgConnect, els.dlgShare].forEach(function (dlg) {
    dlg.addEventListener("close", function () { dlg.returnValue = ""; });
  });

  document.getElementById("btn-browse-save").addEventListener("click", async function () {
    try {
      const res = await apiPost("/api/pick-save-dir", {});
      if (!res.cancelled && res.downloadDir) {
        document.getElementById("inp-download-dir").value = res.downloadDir;
      }
    } catch (e) {
      showToast(e.message, "error");
    }
  });

  document.getElementById("form-settings").addEventListener("submit", async function (e) {
    e.preventDefault();
    try {
      const res = await apiPost("/api/settings", {
        deviceName: document.getElementById("inp-device-name").value.trim(),
        parallelStreams: Number(document.getElementById("inp-streams").value),
        downloadDir: document.getElementById("inp-download-dir").value.trim(),
        autoAccept: document.getElementById("chk-auto-accept").checked,
        verifySha256: document.getElementById("chk-verify-sha").checked,
        allowWebGuest: document.getElementById("chk-web-guest").checked
      });
      state.settings = res.settings;
      if (state.self) state.self.Name = state.settings.DeviceName;
      renderAll();
      els.dlgSettings.close("save");
      showToast("Settings saved.", "success");
    } catch (err) {
      showToast(err.message, "error");
    }
  });

  document.getElementById("form-connect-ip").addEventListener("submit", async function (e) {
    e.preventDefault();
    const ip = document.getElementById("inp-peer-ip").value.trim();
    const port = Number(document.getElementById("inp-peer-port").value || 48720);
    try {
      const res = await apiPost("/api/peer/connect", { ip: ip, port: port });
      if (res.peer) {
        state.selectedPeerId = res.peer.Id;
        const fresh = await apiGet("/api/state");
        state.peers = fresh.peers || [];
        renderPeers();
        renderMessages();
        showToast("Connected to " + res.peer.Name, "success");
      }
      els.dlgConnect.close("connect");
    } catch (err) {
      showToast(err.message, "error");
    }
  });

  init();
})();
