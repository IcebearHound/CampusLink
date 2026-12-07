(() => {
  "use strict";
  const $ = id => document.getElementById(id);
  const first = location.hash.slice(1);
  history.replaceState(null, "", location.pathname);
  const token = /^[0-9a-f]{24}\.[0-9a-f]{32}$/;
  let second, media, frame, busy = false;
  const canvas = document.createElement("canvas");
  const cx = canvas.getContext("2d", { willReadFrequently: true });
  const message = e => $("status").textContent = typeof e === "string" ? e : e.message;
  const show = (step, title, lead, mode) => {
    $("step").textContent = step;
    $("title").textContent = title;
    $("lead").textContent = lead;
    $("scan").hidden = mode !== "scan";
    $("verify").hidden = mode !== "verify";
    message("");
  };
  const stop = () => {
    if (frame) cancelAnimationFrame(frame);
    media?.getTracks().forEach(t => t.stop());
    media = null;
    $("video").srcObject = null;
    $("video").hidden = true;
    $("camera").textContent = "打开相机";
  };
  const parse = value => {
    try {
      const url = new URL(value.trim());
      const secret = url.hash.slice(1);
      if (url.origin === location.origin && url.pathname === "/pair/" && !url.search && token.test(secret)) return secret;
    } catch { }
    throw Error("这不是此服务的 CampusLink 二维码。");
  };
  const api = async (path, payload) => {
    const res = await fetch("/api/" + path, {
      method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload), signal: AbortSignal.timeout(9000)
    });
    const data = await res.json();
    if (!res.ok) throw Error(data.error || "配对服务暂不可用。");
    return data;
  };
  async function preview(value) {
    if (busy) return;
    stop();
    busy = true;
    try {
      const decoded = parse(value);
      if (decoded === first) throw Error("扫到了同一台电脑，请扫描另一台。");
      const info = await api("qr-preview", { first, second: decoded });
      second = decoded;
      $("host").textContent = info.host;
      $("join").textContent = info.join;
      show("02 / 02", "确认两台电脑", "核对设备名。发起后，请在监听端电脑上点允许。", "verify");
    } catch (e) { message(e); }
    finally { busy = false; }
  }
  function decode(source, width, height) {
    const ratio = Math.min(1, 850 / Math.max(width, height));
    canvas.width = Math.max(1, Math.round(width * ratio));
    canvas.height = Math.max(1, Math.round(height * ratio));
    cx.drawImage(source, 0, 0, canvas.width, canvas.height);
    const frame = cx.getImageData(0, 0, canvas.width, canvas.height);
    return window.jsQR(frame.data, frame.width, frame.height, { inversionAttempts: "dontInvert" })?.data;
  }
  let lastFrame = 0;
  const scanFrame = t => {
    if (!media) return;
    const video = $("video");
    if (video.readyState >= 2 && t - lastFrame > 150) {
      lastFrame = t;
      const found = decode(video, video.videoWidth, video.videoHeight);
      if (found) { void preview(found); return; }
    }
    frame = requestAnimationFrame(scanFrame);
  };
  $("camera").addEventListener("click", async () => {
    if (media) { stop(); return; }
    if (busy) return;
    busy = true;
    try {
      if (!navigator.mediaDevices?.getUserMedia) throw Error("此浏览器不支持网页相机。请使用照片或链接。");
      media = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: "environment" } }, audio: false });
      $("video").hidden = false;
      $("video").srcObject = media;
      await $("video").play();
      $("camera").textContent = "关闭相机";
      message("");
      frame = requestAnimationFrame(scanFrame);
    } catch { stop(); message("无法使用相机。可展开下方选项，从照片识别二维码。"); }
    finally { busy = false; }
  });
  $("photo").addEventListener("change", async e => {
    const file = e.target.files[0];
    e.target.value = "";
    if (!file) return;
    if (file.size > 16 * 1024 * 1024) { message("照片太大，请裁切二维码区域后重试。"); return; }
    try {
      const bmp = await createImageBitmap(file);
      let value;
      try { value = decode(bmp, bmp.width, bmp.height); } finally { bmp.close(); }
      if (!value) { message("照片没有可识别的二维码。"); return; }
      await preview(value);
    } catch { message("无法读取照片，请换一张。"); }
  });
  $("paste").addEventListener("click", () => void preview($("url").value));
  $("rescan").addEventListener("click", () => show("01 / 02", "扫描第二台电脑", "在另一台电脑打开加入端二维码。", "scan"));
  $("send").addEventListener("click", async () => {
    $("send").disabled = true;
    try {
      await api("qr-match", { first, second });
      show("请求已发送", "回到电脑完成配对", "在监听端点允许，两台电脑会直接连接。现在可以关闭手机页面。", "done");
    } catch (e) { message(e); }
    finally { $("send").disabled = false; }
  });
  addEventListener("pagehide", stop);
  if (token.test(first)) show("01 / 02", "扫描第二台电脑", "第一台已录入。在另一台电脑显示二维码，再从这个页面扫描。", "scan");
  else show("等待第一台", "先扫描一台电脑", "请用手机相机扫描 CampusLink 设备页上的第一个二维码，然后在此页扫描第二个。", "idle");
})();
