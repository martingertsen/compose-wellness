(function () {
  "use strict";

  const elements = {
    status: document.getElementById("status"),
    currentStack: document.getElementById("current-stack"),
    button: document.getElementById("update-all"),
    message: document.getElementById("message"),
    console: document.getElementById("console"),
    autoscroll: document.getElementById("autoscroll"),
    copyConsole: document.getElementById("copy-console"),
    clearConsole: document.getElementById("clear-console"),
    summary: document.getElementById("summary"),
    summaryTitle: document.getElementById("summary-title"),
    countSuccess: document.getElementById("count-success"),
    countFailed: document.getElementById("count-failed"),
    countSkipped: document.getElementById("count-skipped"),
    countRecreated: document.getElementById("count-recreated"),
    countCleanup: document.getElementById("count-cleanup"),
    countDuration: document.getElementById("count-duration"),
    startedAt: document.getElementById("started-at"),
    finishedAt: document.getElementById("finished-at"),
    resultsBody: document.querySelector("#results tbody"),
    themeToggle: document.getElementById("theme-toggle"),
    stacks: document.getElementById("stacks"),
    refreshStacks: document.getElementById("refresh-stacks"),
    rootDisplay: document.getElementById("root-display"),
    rootPath: document.getElementById("root-path"),
    rootForm: document.getElementById("root-form"),
    rootInput: document.getElementById("root-input"),
    rootSave: document.getElementById("root-save"),
    rootCancel: document.getElementById("root-cancel"),
    version: document.getElementById("version"),
    selfUpdate: document.getElementById("self-update"),
    selfUpdateText: document.getElementById("self-update-text"),
    selfUpdateLink: document.getElementById("self-update-link"),
    selfUpdateIgnore: document.getElementById("self-update-ignore"),
    selfUpdateButton: document.getElementById("self-update-button"),
  };

  // Root directory: shown in the top bar, editable in place when the server allows it.
  let rootDirectory = "";
  // Version at page load; a different value from /api/settings later means the upgrade landed.
  let runningVersion = null;
  // Block further actions from confirmation until restart, failure or timeout.
  let selfUpdating = false;
  // True while an Update All runs; the server refuses a self-update then, so the button follows suit.
  let updateRunning = false;
  // One place decides whether anything that starts work may be pressed: the self-update button
  // and the per-folder update buttons are all blocked while an update or a self-update runs.
  function reflectUpdateButtons() {
    reflectPreferences();
    elements.selfUpdateButton.disabled = selfUpdating || updateRunning;
    elements.selfUpdateButton.title = updateRunning ? "Wait for the running update to finish" : "";
    for (const button of elements.stacks.querySelectorAll(".stack-update")) {
      button.disabled = selfUpdating || updateRunning;
    }
  }

  async function loadSettings(attempt) {
    attempt = attempt || 0;
    try {
      const response = await fetch("/api/settings");
      if (!response.ok) {
        throw new Error("HTTP " + response.status);
      }
      const settings = await response.json();
      rootDirectory = settings.rootDirectory;
      runningVersion = settings.version || null;
      elements.rootPath.textContent = rootDirectory;
      elements.version.textContent = settings.version ? "Compose Wellness " + settings.version + "." : "";
      elements.rootDisplay.disabled = !settings.canChangeRootDirectory;
      elements.rootDisplay.title = settings.canChangeRootDirectory
        ? "Click to change the folder that is scanned for stacks"
        : "Changing the folder is disabled by configuration";
      renderUpdateNotice(settings);
      if (panel.open && !checkingRelease) showVersions(settings);
      // The server started a fresh release check because its result was stale; ask again a few
      // times so a release published minutes ago shows up without waiting for the next timer run.
      if (settings.checking && !settings.updateAvailable && attempt < 5) {
        setTimeout(function () { loadSettings(attempt + 1); }, 3000);
      }
    } catch (error) {
      elements.rootPath.textContent = "unknown";
      elements.rootDisplay.disabled = true;
    }
  }

  function showRootEditor(show) {
    elements.rootDisplay.hidden = show;
    elements.rootForm.hidden = !show;
    if (show) {
      elements.rootInput.value = rootDirectory;
      elements.rootInput.focus();
      elements.rootInput.select();
    } else if (elements.message.classList.contains("error")) {
      // A validation error from a failed save belongs to the editor; closing it clears the error.
      setMessage("");
    }
  }

  async function saveRootDirectory(event) {
    event.preventDefault();
    const value = elements.rootInput.value.trim();
    if (value === rootDirectory) {
      showRootEditor(false);
      return;
    }

    elements.rootSave.disabled = true;
    try {
      const response = await fetch("/api/settings/root-directory", {
        method: "PUT",
        headers: { "Content-Type": "application/json", "X-Requested-With": "ComposeWellness" },
        body: JSON.stringify({ rootDirectory: value }),
      });
      const body = await response.json().catch(function () { return {}; });
      if (!response.ok) {
        setMessage(body.error || ("The server returned HTTP " + response.status + "."), true);
        return;
      }
      rootDirectory = body.rootDirectory;
      elements.rootPath.textContent = rootDirectory;
      showRootEditor(false);
      setMessage("Folder changed to " + rootDirectory + ".");
      loadStacks();
    } catch (error) {
      setMessage("Could not reach the server: " + error.message, true);
    } finally {
      elements.rootSave.disabled = false;
    }
  }

  elements.rootDisplay.addEventListener("click", function () { showRootEditor(true); });
  elements.rootCancel.addEventListener("click", function () { showRootEditor(false); });
  elements.rootInput.addEventListener("keydown", function (event) {
    if (event.key === "Escape") {
      showRootEditor(false);
    }
  });
  elements.rootForm.addEventListener("submit", saveRootDirectory);
  loadSettings();

  let diskRequest = 0;
  async function refreshDisk() {
    const request = ++diskRequest;
    let disk;
    try {
      const response = await fetch("/api/disk", { cache: "no-store" });
      if (response.ok) disk = await response.json();
    } catch { /* Show an unavailable reading instead of stale usage. */ }
    if (request !== diskRequest) return;
    const indicator = document.getElementById("disk");
    if (disk) indicator.hidden = !disk.showHostDisk;
    else if (!indicator.dataset.level) indicator.hidden = false;
    const level = disk?.level || "unknown";
    document.getElementById("disk").dataset.level = level;
    document.getElementById("disk-label").textContent =
      "Host disk" + (disk ? " " + disk.path : "") +
      (level === "warning" || level === "critical" ? " · " + level : "");
    const meter = document.getElementById("disk-meter");
    meter.hidden = level === "unknown";
    meter.value = disk?.usedPercent ?? 0;
    document.getElementById("disk-detail").textContent = meter.hidden ? "Usage unavailable" :
      disk.usedPercent + "% used · " + (disk.freeBytes / 1073741824).toFixed(1) + " GiB free";
  }
  refreshDisk();
  setInterval(refreshDisk, 60000);

  // Self-update: the server only writes a trigger file; a root-owned systemd unit does the rest
  // and restarts the service, so this page waits for the version to change and then reloads.
  // "Ignore this version" is remembered per browser. A newer release has a different version
  // string, so it shows the notice again without any expiry logic.
  const ignoredVersionKey = "ignoredUpdateVersion";
  let latestVersionShown = null;

  function ignoredVersion() {
    try {
      return localStorage.getItem(ignoredVersionKey);
    } catch (error) {
      return null;
    }
  }

  function renderUpdateNotice(settings) {
    const ignored = settings.latestVersion && settings.latestVersion === ignoredVersion();
    if (selfUpdating || !settings.updateAvailable || !settings.latestVersion || ignored) {
      if (!selfUpdating) {
        elements.selfUpdate.hidden = true;
      }
      return;
    }
    latestVersionShown = settings.latestVersion;
    elements.selfUpdate.classList.remove("error");
    elements.selfUpdateText.textContent = "Version " + settings.latestVersion + " of Compose Wellness is available.";
    elements.selfUpdateLink.hidden = !settings.releaseUrl;
    if (settings.releaseUrl) {
      elements.selfUpdateLink.href = settings.releaseUrl;
    }
    elements.selfUpdateButton.hidden = !settings.canSelfUpdate;
    reflectUpdateButtons();
    elements.selfUpdate.hidden = false;
  }

  function setUpdateNotice(text, isError) {
    elements.selfUpdateText.textContent = text;
    elements.selfUpdate.classList.toggle("error", Boolean(isError));
    elements.selfUpdate.hidden = false;
  }

  async function startSelfUpdate() {
    const confirmed = window.confirm("Compose Wellness will download the latest release, restart and reload this page. Continue?");
    if (!confirmed) {
      return;
    }

    if (panel.open) {
      panel.close();
      elements.selfUpdateLink.hidden = !releaseInfo.releaseUrl;
      if (releaseInfo.releaseUrl) elements.selfUpdateLink.href = releaseInfo.releaseUrl;
    }
    selfUpdating = true;
    reflectUpdateButtons();
    elements.button.disabled = true;
    try {
      const response = await fetch("/api/self-update", { method: "POST", headers: { "X-Requested-With": "ComposeWellness" } });
      const body = await response.json().catch(function () { return {}; });
      if (!response.ok) {
        selfUpdating = false;
        setUpdateNotice(body.error || ("The server returned HTTP " + response.status + "."), true);
        reflectUpdateButtons();
        elements.button.disabled = false;
        return;
      }
      setUpdateNotice("Updating to " + body.latestVersion + ", this takes about a minute. The page reloads when the new version is running.");
      waitForNewVersion(Date.now() + 3 * 60 * 1000);
    } catch (error) {
      selfUpdating = false;
      setUpdateNotice("Could not reach the server: " + error.message, true);
      reflectUpdateButtons();
      elements.button.disabled = false;
    }
  }

  function waitForNewVersion(deadline) {
    setTimeout(async function () {
      try {
        const response = await fetch("/api/settings", { cache: "no-store" });
        if (response.ok) {
          const settings = await response.json();
          if (settings.version && runningVersion !== null && settings.version !== runningVersion) {
            window.location.reload();
            return;
          }
        }
      } catch (error) {
        // The service is restarting; keep polling.
      }
      if (Date.now() < deadline) {
        waitForNewVersion(deadline);
        return;
      }
      selfUpdating = false;
      setUpdateNotice("The update did not finish. On the host run: journalctl -u compose-wellness-update", true);
      reflectUpdateButtons();
      elements.button.disabled = false;
    }, 2000);
  }

  elements.selfUpdateButton.addEventListener("click", startSelfUpdate);

  function ignoreThisVersion(event) {
    event.preventDefault();
    if (!latestVersionShown) {
      return;
    }
    try {
      localStorage.setItem(ignoredVersionKey, latestVersionShown);
    } catch (error) {
      // Storage unavailable: the notice stays hidden until the page is reloaded.
    }
    elements.selfUpdate.hidden = true;
    setMessage("Version " + latestVersionShown + " is ignored in this browser. The notice returns for the next release.");
  }

  elements.selfUpdateIgnore.addEventListener("click", ignoreThisVersion);

  // Detected stacks: what Update All would process right now.
  async function loadStacks() {
    elements.refreshStacks.disabled = true;
    elements.refreshStacks.classList.add("spinning");
    try {
      const response = await fetch("/api/stacks");
      if (!response.ok) {
        throw new Error("HTTP " + response.status);
      }
      renderStacks(await response.json());
    } catch (error) {
      renderStacksMessage("Could not load the stack list: " + error.message);
    } finally {
      elements.refreshStacks.disabled = false;
      elements.refreshStacks.classList.remove("spinning");
    }
  }

  function renderStacks(data) {
    if (data.error) {
      renderStacksMessage(data.error);
      return;
    }
    if (data.rootDirectory && data.rootDirectory !== rootDirectory) {
      // Another browser changed the folder; keep the top bar in sync.
      rootDirectory = data.rootDirectory;
      elements.rootPath.textContent = rootDirectory;
    }
    if (data.stacks.length === 0) {
      renderStacksMessage("No stacks found in " + data.rootDirectory + ". A stack is a directory containing an update.sh or a Compose file.");
      return;
    }

    elements.stacks.textContent = "";
    for (const stack of data.stacks) {
      const chip = document.createElement("span");
      chip.className = "stack-chip";
      chip.title = stack.kind === "customScript" ? "Updated by its own update.sh" : "Compose file: " + stack.composeFile;
      chip.appendChild(document.createTextNode(stack.name));
      if (stack.kind === "customScript") {
        const tag = document.createElement("span");
        tag.className = "tag";
        tag.textContent = "script";
        chip.appendChild(tag);
      }
      // Hover button that updates this folder alone. It is absolutely positioned (see style.css),
      // so showing it overlaps the neighbouring chip instead of pushing the list around.
      const update = document.createElement("button");
      update.type = "button";
      update.className = "stack-update";
      update.title = "Update " + stack.name + " only";
      update.setAttribute("aria-label", "Update " + stack.name + " only");
      update.disabled = updateRunning || selfUpdating;
      update.innerHTML = '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M21 12a9 9 0 1 1-2.6-6.4"/><path d="M21 3v6h-6"/></svg>';
      update.addEventListener("click", function () { startUpdate(stack.name); });
      chip.appendChild(update);
      elements.stacks.appendChild(chip);
    }
  }

  function renderStacksMessage(text) {
    elements.stacks.textContent = "";
    const message = document.createElement("span");
    message.className = "empty";
    message.textContent = text;
    elements.stacks.appendChild(message);
  }

  elements.refreshStacks.addEventListener("click", loadStacks);

  // Console tools. Clearing only affects this page: the server keeps its log and replays it on
  // the next reconnect or reload. Copying falls back to the old execCommand path because
  // navigator.clipboard only exists on https:// and localhost, not on a plain http:// LAN address.
  function clearConsoleOnPage() {
    clearConsole();
    setMessage("Console cleared on this page. Reloading brings the retained log back.");
  }

  async function copyConsoleToClipboard() {
    const text = elements.console.textContent;
    if (text.length === 0) {
      setMessage("The console is empty.", true);
      return;
    }

    try {
      if (navigator.clipboard && window.isSecureContext) {
        await navigator.clipboard.writeText(text);
      } else {
        const area = document.createElement("textarea");
        area.value = text;
        area.setAttribute("readonly", "");
        area.style.position = "fixed";
        area.style.opacity = "0";
        document.body.appendChild(area);
        area.select();
        const copied = document.execCommand("copy");
        document.body.removeChild(area);
        if (!copied) {
          throw new Error("the browser refused the copy command");
        }
      }
      setMessage("Console output copied to the clipboard.");
    } catch (error) {
      setMessage("Could not copy the console output: " + error.message, true);
    }
  }

  elements.clearConsole.addEventListener("click", clearConsoleOnPage);
  elements.copyConsole.addEventListener("click", copyConsoleToClipboard);
  loadStacks();

  // Theme: follow the browser unless the user toggled manually during this browser session.
  const darkQuery = window.matchMedia("(prefers-color-scheme: dark)");

  function isDarkActive() {
    const forced = document.documentElement.getAttribute("data-theme");
    return forced ? forced === "dark" : darkQuery.matches;
  }

  function reflectTheme() {
    const dark = isDarkActive();
    document.documentElement.classList.toggle("is-dark", dark);
    const label = dark ? "Switch to light mode" : "Switch to dark mode";
    elements.themeToggle.setAttribute("aria-label", label);
    elements.themeToggle.title = label;
  }

  function toggleTheme() {
    applyTheme(isDarkActive() ? "light" : "dark");
  }

  function applyTheme(next) {
    if (next) document.documentElement.setAttribute("data-theme", next);
    else document.documentElement.removeAttribute("data-theme");
    try {
      sessionStorage.setItem("theme", next);
    } catch (error) {
      // Storage unavailable: the choice still applies until the page is reloaded.
    }
    reflectTheme();
  }

  const byId = id => document.getElementById(id);
  const panel = byId("settings-panel");
  const form = byId("preferences");
  const folder = byId("settings-folder");
  const cleanNow = byId("clean-now");
  let saved = null;
  let saving = false;
  let checkingRelease = false;
  let releaseInfo = null;
  const releaseButton = byId("check-release");
  const allowSelfUpdate = form.elements.namedItem("allowSelfUpdate");

  function feedback(text, error = false) {
    byId("settings-feedback").textContent = text;
    byId("settings-feedback").classList.toggle("error", error);
  }

  async function api(url, method = "GET", data) {
    const response = await fetch("/api/" + url, {
      method, cache: "no-store",
      headers: { "Content-Type": "application/json", "X-Requested-With": "ComposeWellness" },
      body: JSON.stringify(data)
    });
    const body = await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(body.error || "Request failed (" + response.status + ").");
    return body;
  }

  function readPreferences() {
    const result = {};
    for (const key of Object.keys(saved)) {
      const field = form.elements.namedItem(key);
      if (field === allowSelfUpdate && field.disabled) {
        result[key] = saved[key];
        continue;
      }
      result[key] = field.type === "checkbox" ? field.checked :
        field.type === "number" ? field.valueAsNumber : field.value;
    }
    return result;
  }

  function reflectPreferences() {
    if (!panel.open) return;
    const locked = !saved || saving || updateRunning || selfUpdating;
    const changed = saved && JSON.stringify(saved) !== JSON.stringify(readPreferences());
    byId("save-settings").disabled = locked;
    const available = !!releaseInfo?.updateAvailable && !releaseInfo.updateCheckError;
    const pending = changed || folder.value !== folder.defaultValue ||
      byId("settings-theme").value !== (document.documentElement.dataset.theme || "");
    releaseButton.textContent = checkingRelease ? "Checking…" : available ? "Update now" : "Check for updates";
    releaseButton.disabled = !saved || !releaseInfo?.updateRepository || saving || checkingRelease ||
      (available && (locked || pending || !releaseInfo.canSelfUpdate));
    byId("self-update-hint").textContent = !releaseInfo?.selfUpdateSupported ?
      "Self-update is disabled or not configured on this host." :
      available && pending ? "Save changes before updating." :
      !releaseInfo.canSelfUpdate ? "Enable self-update and save to install releases here." :
      "Allow installation of new releases from this dashboard.";
    byId("close-settings").disabled = saving;
    for (const group of form.querySelectorAll("fieldset")) group.disabled = saving;
    cleanNow.disabled = locked || changed || !(saved.pruneImages || saved.pruneBuildCache);
    byId("clean-hint").textContent = updateRunning ? "Wait for the current operation to finish." :
      changed ? "Save changes before running cleanup." :
      cleanNow.disabled ? "" : "Runs once with the saved targets, even if automatic cleanup is off.";
  }

  function showVersions(info) {
    const link = byId("settings-github");
    link.hidden = !info.updateRepository;
    link.href = "https://github.com/" + info.updateRepository;
    byId("versions").textContent = "Installed " + info.version + " · " +
      (!info.updateRepository ? "Checks disabled" : info.checking ? "Checking…" :
        info.updateCheckError || ("Latest " + (info.latestVersion || "unknown")));
    releaseInfo = info;
    allowSelfUpdate.disabled = !info.selfUpdateSupported;
    if (!info.selfUpdateSupported) allowSelfUpdate.checked = false;
    reflectPreferences();
  }

  releaseButton.onclick = async () => {
    if (releaseInfo?.updateAvailable && !releaseInfo.updateCheckError) {
      await startSelfUpdate();
      return;
    }
    await checkRelease(true);
  };

  async function checkRelease(force) {
    if (checkingRelease) return;
    checkingRelease = true;
    reflectPreferences();
    try {
      if (force) await api("check-release", "POST");
      for (let i = 0; i < 20; i++) {
        const info = await api("settings");
        showVersions(info);
        if (!info.checking) {
          renderUpdateNotice(info);
          return;
        }
        await new Promise(resolve => setTimeout(resolve, 1000));
      }
      feedback("Check still running. Reopen Settings shortly.");
    } catch (error) { feedback(error.message, true); }
    finally { checkingRelease = false; reflectPreferences(); }
  }

  const systemInfo = byId("system-info");
  const systemData = byId("system-data");
  let systemRequest = 0;

  function infoGroup(title, entries) {
    const heading = document.createElement("h3");
    heading.textContent = title;
    const list = document.createElement("dl");
    for (const [label, value] of entries) {
      const term = document.createElement("dt");
      const description = document.createElement("dd");
      term.textContent = label;
      description.textContent = value || "Unavailable";
      list.append(term, description);
    }
    systemData.append(heading, list);
  }

  async function refreshSystem() {
    if (!systemInfo.open || !panel.open) return;
    const request = ++systemRequest;
    const button = byId("refresh-system");
    button.disabled = true;
    systemData.textContent = "Reading host information…";
    try {
      const host = await api("system-info");
      if (request !== systemRequest) return;
      const s = host.settings;
      const minutes = Math.floor(host.uptimeSeconds / 60);
      const onOff = value => value ? "On" : "Off";
      systemData.replaceChildren();
      infoGroup("Host", [
        ["Hostname", host.hostname], ["OS", host.os], ["Architecture", host.architecture],
        ["Uptime", Math.floor(minutes / 1440) + "d " + Math.floor(minutes / 60) % 24 + "h " + minutes % 60 + "m"],
        ["Docker Engine", host.dockerEngine], ["Docker Compose", host.dockerCompose]
      ]);
      infoGroup("Active configuration", [
        ["Stack folder", host.rootDirectory], ["Folder changes", onOff(host.allowRootDirectoryChange)],
        ["Remove orphans", onOff(s.removeOrphans)], ["Data directory", host.dataDirectory],
        ["Log directory", host.logDirectory || "Disabled"], ["Live log lines", String(s.maxLogLines)],
        ["Archived logs", String(s.retainedLogFiles)], ["Filesystem", s.diskPath],
        ["Warning / critical", s.diskWarningPercent + "% / " + s.diskCriticalPercent + "%"],
        ["Host disk display", onOff(s.showHostDisk)], ["Automatic cleanup", onOff(host.cleanupEnabled)],
        ["Cleanup targets", s.pruneImages || s.pruneBuildCache ? targets(s) : "None"],
        ["Self-update", host.selfUpdateSupported ? onOff(host.selfUpdateEnabled) : "Disabled on host"],
        ["Repository", host.updateRepository || "Disabled"], ["Trigger file", host.selfUpdateTriggerFile || "Not configured"]
      ]);
      const last = host.lastAutomaticCleanup;
      infoGroup("Last automatic cleanup", last ? [
        ["Finished", new Date(last.finishedAt).toLocaleString()], ["Result", last.success ? "Successful" : "Failed"],
        ["Images freed", last.images || "Not reported"], ["Cache freed", last.cache || "Not reported"]
      ] : [["Result", "No recorded run yet"]]);
    } catch (error) {
      if (request === systemRequest) systemData.textContent = error.message;
    } finally {
      if (request === systemRequest) button.disabled = false;
    }
  }

  systemInfo.ontoggle = refreshSystem;
  byId("refresh-system").onclick = refreshSystem;
  byId("open-settings").onclick = async () => {
    systemInfo.open = false;
    saved = null;
    panel.showModal();
    panel.querySelector(".settings-body").scrollTop = 0;
    feedback("Loading…");
    reflectPreferences();
    try {
      const [data, info] = await Promise.all([api("preferences"), api("settings")]);
      const select = form.elements.namedItem("diskPath");
      select.replaceChildren(...data.mounts.map(path => new Option(path, path)));
      for (const [key, value] of Object.entries(data.settings)) {
        const field = form.elements.namedItem(key);
        if (field.type === "checkbox") field.checked = value;
        else field.value = value;
      }
      for (const key of ["autoCleanup", "pruneImages", "pruneBuildCache"])
        form.elements.namedItem(key).disabled = !data.targetsAllowed;
      folder.disabled = !info.canChangeRootDirectory;
      folder.value = folder.defaultValue = info.rootDirectory;
      byId("settings-theme").value = document.documentElement.dataset.theme || "";
      saved = data.settings;
      showVersions(info);
      if (info.checking) checkRelease(false);
      feedback("");
      reflectPreferences();
    } catch (error) { feedback(error.message, true); }
  };
  byId("close-settings").onclick = () => panel.close();
  panel.oncancel = event => { if (saving) event.preventDefault(); };
  form.oninput = () => { feedback(""); reflectPreferences(); };

  function targets(settings) {
    return [settings.pruneImages && "dangling images", settings.pruneBuildCache && "build cache"]
      .filter(Boolean).join(" and ") + " (minimum age: " + settings.cleanupAgeDays + " days)";
  }

  form.onsubmit = async event => {
    event.preventDefault();
    if (byId("save-settings").disabled) return;
    const next = readPreferences();
    if (next.diskWarningPercent >= next.diskCriticalPercent)
      return feedback("Warning must be below critical.", true);
    if (next.autoCleanup && !(next.pruneImages || next.pruneBuildCache))
      return feedback("Select a cleanup target.", true);
    const warnings = [];
    if (next.removeOrphans && !saved.removeOrphans) warnings.push("Remove orphan containers during stack updates?");
    if (next.autoCleanup && (!saved.autoCleanup || targets(next) !== targets(saved)))
      warnings.push("Automatically remove " + targets(next) + " across the entire Docker host after successful updates?");
    if (next.retainedLogFiles < saved.retainedLogFiles)
      warnings.push("Keep only " + next.retainedLogFiles + " archived logs after the next run?");
    if (warnings.length && !window.confirm(warnings.join("\n\n"))) return;
    saving = true;
    reflectPreferences();
    let folderSaved = false;
    try {
      if (!folder.disabled && folder.value !== folder.defaultValue) {
        const result = await api("settings/root-directory", "PUT", { rootDirectory: folder.value });
        folder.value = folder.defaultValue = rootDirectory = result.rootDirectory;
        elements.rootPath.textContent = rootDirectory;
        folderSaved = true;
        loadStacks();
      }
      saved = await api("preferences", "PUT", next);
      applyTheme(byId("settings-theme").value);
      const info = { ...releaseInfo, canSelfUpdate: releaseInfo.selfUpdateSupported && saved.allowSelfUpdate };
      showVersions(info);
      renderUpdateNotice(info);
      refreshDisk();
      refreshSystem();
      feedback("Settings saved.");
    } catch (error) { feedback((folderSaved ? "Folder saved. " : "") + error.message, true); }
    finally { saving = false; reflectPreferences(); }
  };

  cleanNow.onclick = async () => {
    if (cleanNow.disabled || !window.confirm("Remove " + targets(saved) +
        " across the entire Docker host now? Old rollback images may be removed. Volumes are kept.")) return;
    saving = true;
    reflectPreferences();
    try {
      await api("cleanup", "POST", saved);
      panel.close();
      elements.console?.scrollIntoView({ block: "nearest" });
    } catch (error) { feedback(error.message, true); }
    finally { saving = false; reflectPreferences(); }
  };

  darkQuery.addEventListener("change", reflectTheme);
  elements.themeToggle.addEventListener("click", toggleTheme);
  reflectTheme();

  // Sequence number of the last log line rendered. Sent to the server so a reconnect only
  // receives what this page has not shown yet.
  let lastSequence = 0;
  let currentSessionId = null;
  let eventSource = null;

  const statusLabels = {
    idle: "Idle",
    running: "Updating",
    finished: "Finished",
    failed: "Failed",
  };

  function pad(value) {
    return String(value).padStart(2, "0");
  }

  function formatTime(isoString) {
    const date = new Date(isoString);
    return pad(date.getHours()) + ":" + pad(date.getMinutes()) + ":" + pad(date.getSeconds());
  }

  function formatDateTime(isoString) {
    const date = new Date(isoString);
    return date.getFullYear() + "-" + pad(date.getMonth() + 1) + "-" + pad(date.getDate()) + " " + formatTime(isoString);
  }

  // .NET serializes TimeSpan as "[d.]hh:mm:ss[.fffffff]".
  function formatDuration(timeSpan) {
    const match = /^(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})/.exec(timeSpan || "");
    if (!match) {
      return "-";
    }
    const hours = Number(match[1] || 0) * 24 + Number(match[2]);
    const minutes = Number(match[3]);
    const seconds = Number(match[4]);
    return hours > 0 ? pad(hours) + ":" + pad(minutes) + ":" + pad(seconds) : pad(minutes) + ":" + pad(seconds);
  }

  function setMessage(text, isError) {
    elements.message.textContent = text || "";
    elements.message.classList.toggle("error", Boolean(isError));
  }

  // Compose prints a new line for every progress step of every image layer ("<id> Downloading
  // 6.9MB", "<id> Extracting 15MB", ...). The server log keeps them all; the console shows one
  // live line per layer instead, the way a terminal would overwrite it. Layers are keyed by the
  // 12 character id at the start of the line, and the map is forgotten at every app line so a
  // later command that mentions the same id gets a fresh line.
  const layerLinePattern = /^\s*([0-9a-f]{12})\s+\S/;
  const layerLines = new Map();

  function clearConsole() {
    elements.console.textContent = "";
    layerLines.clear();
  }

  function appendLogEntries(entries) {
    if (entries.length === 0) {
      return;
    }

    const fragment = document.createDocumentFragment();
    for (const entry of entries) {
      lastSequence = Math.max(lastSequence, entry.sequence);

      if (entry.source !== "app") {
        const match = layerLinePattern.exec(entry.text);
        if (match) {
          const existing = layerLines.get(match[1]);
          if (existing) {
            existing.textContent = entry.text;
            continue;
          }
        }
        const out = document.createElement("span");
        out.className = "out";
        out.textContent = entry.text;
        if (match) {
          layerLines.set(match[1], out);
        }
        fragment.appendChild(out);
        fragment.appendChild(document.createTextNode("\n"));
        continue;
      }

      layerLines.clear();
      const line = document.createElement("span");
      line.className = entry.text.startsWith("===") ? "app heading" : "app";
      line.textContent = entry.text === "" ? "" : "[" + formatTime(entry.timestamp) + "] " + entry.text;
      fragment.appendChild(line);
      fragment.appendChild(document.createTextNode("\n"));
    }

    elements.console.appendChild(fragment);

    if (elements.autoscroll.checked) {
      elements.console.scrollTop = elements.console.scrollHeight;
    }
  }

  function renderStatus(status) {
    if (status.sessionId && status.sessionId !== currentSessionId) {
      // A new update started (possibly while this page was disconnected); its log replaces the old one.
      currentSessionId = status.sessionId;
      clearConsole();
      elements.summary.hidden = true;
      // The update just discovered the stacks itself, so the preview is refreshed to match.
      if (status.state === "running") {
        loadStacks();
      }
    }

    elements.status.textContent = statusLabels[status.state] || status.state;
    elements.status.className = "badge " + status.state;
    elements.currentStack.textContent = status.state === "running" && status.currentStack ? status.currentStack : "";
    updateRunning = status.state === "running";
    elements.button.disabled = updateRunning || selfUpdating;
    reflectUpdateButtons();

    if (status.state === "running") {
      setMessage(status.cleanupOnly ? "Docker cleanup in progress…" : "Update in progress. Closing this page does not stop it.");
    } else if (status.state === "idle") {
      setMessage("");
    }

    if (status.summary) {
      renderSummary(status);
      refreshDisk();
    }
  }

  function formatCleanup(bytes) {
    if (bytes == null) return "—";
    const units = ["B", "kB", "MB", "GB", "TB", "PB", "EB"];
    let unit = 0;
    while (bytes >= 1000 && unit < units.length - 1) {
      bytes /= 1000;
      unit++;
    }
    return Number(bytes.toFixed(2)) + " " + units[unit];
  }

  function renderSummary(status) {
    const summary = status.summary;
    const operation = status.cleanupOnly ? "Cleanup" : "Update";
    elements.summaryTitle.textContent = operation + (status.state === "failed" ? " finished with failures" : " complete");
    for (const count of [elements.countSuccess, elements.countFailed, elements.countSkipped, elements.countRecreated])
      count.parentElement.hidden = !!status.cleanupOnly;
    elements.resultsBody.closest(".table-wrap").hidden = !!status.cleanupOnly;
    elements.countSuccess.textContent = summary.successful;
    elements.countFailed.textContent = summary.failed;
    elements.countSkipped.textContent = summary.skipped;
    elements.countRecreated.textContent = summary.recreated;
    elements.countCleanup.parentElement.hidden = !summary.cleanupEnabled;
    elements.countCleanup.textContent = formatCleanup(summary.cleanupBytes);
    elements.countCleanup.title = summary.cleanupBytes == null ?
      "Cleanup skipped or no complete total reported" : "Total reclaimed from images and build cache";
    elements.countDuration.textContent = formatDuration(summary.duration);
    elements.startedAt.textContent = status.startedAt ? "Started " + formatDateTime(status.startedAt) + "." : "";
    elements.finishedAt.textContent = status.finishedAt ? "Finished " + formatDateTime(status.finishedAt) + "." : "";

    elements.resultsBody.textContent = "";
    for (const result of status.results) {
      const row = document.createElement("tr");
      row.appendChild(cell("name", result.name));
      row.appendChild(cell("result " + result.outcome, result.outcome.toUpperCase()));
      row.appendChild(cell("duration", result.outcome === "skipped" ? "-" : formatDuration(result.duration)));
      row.appendChild(cell("details", result.message || ""));
      elements.resultsBody.appendChild(row);
    }

    elements.summary.hidden = false;
    setMessage("");
  }

  function cell(className, text) {
    const td = document.createElement("td");
    td.className = className;
    td.textContent = text;
    return td;
  }

  function connect() {
    if (eventSource) {
      eventSource.close();
    }

    // The browser reconnects on its own and sends the last event id it saw, so the query
    // parameter only matters for the very first connection.
    eventSource = new EventSource("/api/events?after=" + lastSequence);

    eventSource.addEventListener("status", function (event) {
      renderStatus(JSON.parse(event.data));
    });

    eventSource.addEventListener("log", function (event) {
      appendLogEntries([JSON.parse(event.data)]);
    });

    eventSource.addEventListener("open", function () {
      if (elements.status.textContent === "Disconnected") {
        setMessage("");
      }
    });

    eventSource.addEventListener("error", function () {
      elements.status.textContent = "Disconnected";
      elements.status.className = "badge";
      setMessage("Connection to the server lost. Reconnecting...", true);
    });
  }

  // Without a stack name every stack folder is updated; with one, only that folder.
  async function startUpdate(stack) {
    elements.button.disabled = true;
    updateRunning = true;
    reflectUpdateButtons();
    setMessage(stack ? "Starting update of " + stack + "..." : "Starting update...");

    const url = stack ? "/api/update?stack=" + encodeURIComponent(stack) : "/api/update";
    try {
      // The server requires this header as a CSRF guard; see Program.cs.
      const response = await fetch(url, { method: "POST", headers: { "X-Requested-With": "ComposeWellness" } });
      if (response.status === 409) {
        setMessage("An update is already running.", true);
      } else if (!response.ok) {
        const body = await response.json().catch(function () { return {}; });
        setMessage(body.error || ("The server returned HTTP " + response.status + "."), true);
        resetAfterFailedStart();
      }
    } catch (error) {
      setMessage("Could not reach the server: " + error.message, true);
      resetAfterFailedStart();
    }
  }

  function resetAfterFailedStart() {
    updateRunning = false;
    elements.button.disabled = selfUpdating;
    reflectUpdateButtons();
  }

  elements.button.addEventListener("click", function () { startUpdate(); });
  connect();
})();
