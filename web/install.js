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
