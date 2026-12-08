(() => {
  const key = "campuslink-appearance";
  const system = matchMedia("(prefers-color-scheme: dark)");
  const root = document.documentElement;
  const meta = document.querySelector('meta[name="theme-color"]');
  const icons = { system: "monitor", light: "sun", dark: "moon" };
  const read = () => {
    try {
      const saved = localStorage.getItem(key);
      if (Object.hasOwn(icons, saved)) return saved;
    } catch { /* Browsers may block storage in private or embedded contexts. */ }
    return "system";
  };
  let preference = read(), picker, icon;
  const apply = () => {
    const dark = preference === "dark" || (preference === "system" && system.matches);
    root.dataset.theme = dark ? "dark" : "light";
    meta.content = dark ? "#1d1728" : "#f7f3ed";
    if (picker) picker.value = preference;
    if (icon) icon.setAttribute("href", "#i-" + icons[preference]);
  };
  apply();
  system.addEventListener("change", apply);
  addEventListener("storage", event => {
    if (event.key === key || event.key === null) { preference = read(); apply(); }
  });
  document.addEventListener("DOMContentLoaded", () => {
    picker = document.getElementById("theme");
    icon = document.querySelector(".theme-icon use");
    picker.addEventListener("change", () => {
      preference = picker.value;
      try { localStorage.setItem(key, preference); } catch { /* Keep the selection for this page. */ }
      apply();
    });
    apply();
  });
})();
