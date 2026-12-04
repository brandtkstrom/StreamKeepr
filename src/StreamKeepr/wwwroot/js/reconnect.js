// Reconnect behaviour from the Blazor Web App template, adapted to the StreamKeepr shell
// (design system Reconnect card). The framework owns the modal and its state classes; this
// module mirrors the state onto <body>, opens the modal only for a hard loss, and retries,
// resumes or reloads. Every button it serves works while the circuit is down, so they are
// found by data hook through one document-level listener rather than Blazor events:
//   [data-reconnect-retry]   the modal's Retry and the "Live updates paused" alerts' Retry
//                            (a failed retry from an alert reloads; from the modal it waits)
//   [data-reconnect-resume]  the modal's Resume
//   [data-reconnect-reload]  the modal's Reload
const reconnectModal = document.getElementById("components-reconnect-modal");

// Mirrored in AppShell.razor.js (onReconnectState) and ReconnectModal.razor (one section each).
const HARD_LOSS = new Set(["failed", "paused", "resume-failed"]);

// The latest reconnect attempt the framework has reported for the current loss.
let currentAttempt = 0;

// Capture on the document runs before every listener on the dialog (AppShell.razor.js's
// included), so a stale report can be stopped before anything acts on it.
document.addEventListener(
  "components-reconnect-state-changed",
  handleReconnectStateChanged,
  true,
);
// Capture, so a component that stops propagation (MudButton does) cannot hide the click.
document.addEventListener("click", onClick, true);

function onClick(event) {
  const target = event.target instanceof Element ? event.target : null;
  const retryButton = target?.closest("[data-reconnect-retry]");
  // Outside the modal (a "Live updates paused" alert) a failed retry reloads the page, as
  // ReconnectNotice's Retry always did; the modal's own Retry waits for the tab instead.
  if (retryButton) void retry({ reloadOnError: !retryButton.closest("#components-reconnect-modal") });
  else if (target?.closest("[data-reconnect-resume]")) void resume();
  else if (target?.closest("[data-reconnect-reload]")) location.reload();
}

function setState(state) {
  if (document.body) document.body.dataset.skReconnect = state;
}

// Shows the hard loss's section (components.css keys on data-reconnect-shown) and names the
// dialog by that section's title (ReconnectModal.razor TitleId).
function showLoss(state) {
  if (!reconnectModal) return;
  reconnectModal.dataset.reconnectShown = state;
  reconnectModal.setAttribute("aria-labelledby", `sk-reconnect-title-${state}`);
}

// Blazor writes its maxRetries into #components-reconnect-max-retries (ReconnectModal.razor);
// null when it is missing or unreadable.
function maxRetries() {
  const text = document.getElementById("components-reconnect-max-retries")?.textContent ?? "";
  const value = Number.parseInt(text, 10);
  return Number.isFinite(value) ? value : null;
}

// Workaround for blazor.web.js: Retry here calls Blazor.reconnect() directly, so when it
// succeeds the framework disposes its own reconnection loop mid-wait. That loop wakes at its
// next 1 s timer tick, breaks out and still reports "failed", raising "Couldn't rejoin the
// server" over a connected page (#420). A loss can only really fail after its last attempt,
// so a "failed" before then is that stale report. Remove once the framework returns instead
// of reporting failure from a disposed loop.
function isStaleFailure() {
  const max = maxRetries();
  return max !== null && currentAttempt < max;
}

function handleReconnectStateChanged(event) {
  const state = event.detail?.state;
  if (state === "show" || state === "hide") {
    currentAttempt = 0;
  } else if (state === "retrying") {
    currentAttempt = event.detail.currentAttempt ?? currentAttempt;
  } else if (state === "failed" && isStaleFailure()) {
    event.stopImmediatePropagation();
    return;
  }

  setState(state ?? "hide");

  // A transient reconnect ("show", "retrying") stays quiet: the drawer shows "Live updates
  // paused" from body[data-sk-reconnect] and playback keeps going. Only a hard circuit loss
  // raises the modal, so the alert and the modal are never both prominent.
  if (HARD_LOSS.has(state)) {
    showLoss(state);
    if (!reconnectModal.open) reconnectModal.showModal();
  } else if (state === "hide") {
    reconnectModal.close();
  }

  if (state === "failed") {
    document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
  } else if (state === "rejected") {
    location.reload();
  }
}

async function retry({ reloadOnError = false } = {}) {
  document.removeEventListener(
    "visibilitychange",
    retryWhenDocumentBecomesVisible,
  );

  if (!window.Blazor) {
    location.reload();
    return;
  }

  try {
    const successful = await window.Blazor.reconnect();
    if (successful === false) {
      // The server is reachable but the circuit is gone.
      const resumed = await window.Blazor.resumeCircuit();
      if (!resumed) location.reload();
      else reconnectModal?.close();
    }
  } catch {
    if (reloadOnError) location.reload();
    else document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
  }
}

async function resume() {
  if (!window.Blazor) {
    location.reload();
    return;
  }

  try {
    const successful = await window.Blazor.resumeCircuit();
    if (!successful) location.reload();
    else reconnectModal?.close();
  } catch {
    setState("resume-failed");
    showLoss("resume-failed");
  }
}

async function retryWhenDocumentBecomesVisible() {
  if (document.visibilityState === "visible") await retry();
}
