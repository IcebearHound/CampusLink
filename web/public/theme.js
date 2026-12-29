(() => {
  const key = "campuslink-appearance";
  const accentKey = "campuslink-accent";
  const system = matchMedia("(prefers-color-scheme: dark)");
  const root = document.documentElement;
  const meta = document.querySelector('meta[name="theme-color"]');
  const icons = { system: "monitor", light: "sun", dark: "moon" };
  const read = (name,choices,fallback) => {
    try {
      const saved = localStorage.getItem(name);
      if (choices.includes(saved)) return saved;
    } catch { /* Browsers may block storage in private or embedded contexts. */ }
    return fallback;
  };
  const readTheme = () => read(key,Object.keys(icons),"system");
  const readAccent = () => read(accentKey,["blue","mint","violet","graphite"],"blue");
  let preference = readTheme(), accent = readAccent(), picker, icon, themes = [], accents = [];
  const apply = () => {
    const dark = preference === "dark" || (preference === "system" && system.matches);
    root.dataset.theme = dark ? "dark" : "light";
    root.dataset.accent = accent;
    meta.content = dark ? "#0b1425" : "#f4f7fc";
    if (picker) picker.value = preference;
    if (icon) icon.setAttribute("href", "#i-" + icons[preference]);
    for (const item of themes) item.checked = item.value === preference;
    for (const item of accents) item.checked = item.value === accent;
  };
  function save(name,value) {
    if (name === key) preference = value;
    else accent = value;
    try { localStorage.setItem(name,value); }
    catch { window.dispatchEvent(new Event("campuslink:preferences-temporary")); }
    apply();
  }
  apply();
  system.addEventListener("change", apply);
  addEventListener("storage", event => {
    if (event.key === key || event.key === null) preference = readTheme();
    if (event.key === accentKey || event.key === null) accent = readAccent();
    apply();
  });
  document.addEventListener("DOMContentLoaded", () => {
    picker = document.getElementById("theme");
    icon = document.querySelector(".theme-icon use");
    themes = document.getElementsByName("theme-choice");
    accents = document.getElementsByName("accent-choice");
    picker.addEventListener("change", () => save(key,picker.value));
    for (const item of themes) item.addEventListener("change",()=>save(key,item.value));
    for (const item of accents) item.addEventListener("change",()=>save(accentKey,item.value));
    apply();
  });
})();
