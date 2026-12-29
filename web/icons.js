const fileTypes = new Map([
  ["photo","jpg jpeg png gif bmp svg webp heic"], ["archive","zip 7z rar gz tar xz"],
  ["video","mp4 mov avi mkv webm"], ["doc","doc docx pdf txt md ppt pptx rtf"], ["chart","xls xlsx csv"]
].flatMap(([glyph,extensions])=>extensions.split(" ").map(ext=>[ext,glyph])));

export function fileIcon(name) {
  const ext = name.includes(".") ? name.split(".").pop().toLowerCase() : "";
  return icon(fileTypes.get(ext) ?? "file");
}

export function icon(name) {
  const ns = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(ns, "svg");
  const use = document.createElementNS(ns, "use");
  svg.setAttribute("class", "icon");
  svg.setAttribute("aria-hidden", "true");
  use.setAttribute("href", "#i-" + name);
  svg.append(use);
  return svg;
}
