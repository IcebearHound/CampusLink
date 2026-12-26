// Mobile browsers keep their own install controls; the page explains where to find them.
export function setupWebInstall() {
  const { userAgent, maxTouchPoints } = navigator;
  const ios = /iPhone|iPad|iPod/.test(userAgent) || (/Macintosh/.test(userAgent) && maxTouchPoints > 1);
  const platform = ios ? "ios" : /Android/i.test(userAgent) ? "android" :
    /Macintosh/.test(userAgent) ? "mac" : "desktop";
  const mobile = platform === "ios" || platform === "android";
  const standalone = matchMedia("(display-mode: standalone)");
  const guides = document.querySelectorAll("[data-install-guide]");
  const button = document.getElementById("install-web-app");
  const ready = document.getElementById("install-ready");
  const status = document.getElementById("install-status");
  let deferredPrompt, installing = false, installed = false;

  const render = () => {
    const openAsApp = standalone.matches || navigator.standalone === true;
    const canPrompt = !openAsApp && !installed && (Boolean(deferredPrompt) || installing);
    button.hidden = !canPrompt;
    button.disabled = installing;
    ready.hidden = !canPrompt;
    for (const guide of guides) guide.hidden = openAsApp || installed || canPrompt || guide.dataset.installGuide !== platform;
    status.textContent = openAsApp ? "正在使用已安装的网页应用。" : installed ? "网页应用已安装。" : "";
  };

  if (!mobile) window.addEventListener("beforeinstallprompt", event => {
    event.preventDefault();
    deferredPrompt = event;
    render();
  });
  window.addEventListener("appinstalled", () => {
    deferredPrompt = undefined;
    installed = true;
    render();
  });
  standalone.addEventListener("change", render);
  button.addEventListener("click", async () => {
    if (!deferredPrompt || installing) return;
    const event = deferredPrompt;
    deferredPrompt = undefined;
    installing = true;
    render();
    try {
      const { outcome } = await event.prompt();
      if (outcome === "accepted") installed = true;
    } catch {
      // If the browser no longer accepts this prompt, show its menu instructions.
    } finally {
      installing = false;
      render();
    }
  });
  render();
}

// A new worker must wait for every open tab. Never reload a live connection
// or discard an unfinished transfer to apply an update.
export async function setupWebUpdates() {
  const workers = navigator.serviceWorker;
  let registration;
  try {
    await workers.register("./sw.js");
    registration = await workers.ready;
  } catch { return; }
  const check = document.getElementById("check-web-update");
  const status = document.getElementById("web-update-status");
  const link = document.querySelector(".nav-download");
  const failed = "暂时无法检查更新，请联网后重试。";
  let checking = false;

  function show(message = "") {
    const ready = Boolean(registration.waiting);
    check.hidden = ready;
    check.disabled = checking || Boolean(registration.installing);
    link.toggleAttribute("data-update",ready);
    if (ready) link.setAttribute("aria-describedby",status.id);
    else link.removeAttribute("aria-describedby");
    status.classList.toggle("ready",ready);
    status.textContent = ready ? "新版已就绪。请等传输完成，关闭所有 CampusLink 网页和网页应用窗口，再重新打开。" :
      registration.installing ? "正在准备新版…" : checking ? "正在检查更新…" : message;
  }

  function observe() {
    const next = registration.installing;
    next?.addEventListener("statechange",() => show(next.state === "redundant" ? failed : ""));
    show();
  }
  registration.addEventListener("updatefound",observe);
  observe();
  check.addEventListener("click",async () => {
    if (!navigator.onLine) { show(failed); return; }
    checking = true;
    show();
    let result;
    try {
      await registration.update();
      result = "当前已是最新版。";
    } catch { result = failed; }
    checking = false;
    show(result);
  });
}
