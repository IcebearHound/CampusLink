import { scannedPairingTarget } from "./protocol.js";

// The decoder is loaded only when the camera or photo picker is used.
const decoder = () => import("jsqr").then(module => module.default);

export function pairingScanner({ onFound, onManual }) {
  const $ = id => document.getElementById(id);
  const dialog = $("scan-dialog"), video = $("scan-video"), input = $("scan-file");
  const preview = $("scan-preview"), retry = $("scan-retry"), status = $("scan-status"), error = $("scan-error");
  const canvas = document.createElement("canvas");
  let revision = 0, timer = 0, stream = null;

  const current = turn => dialog.open && revision === turn;
  const message = (text, problem = "") => {
    status.textContent = text;
    error.textContent = problem;
    error.hidden = !problem;
  };

  function stop() {
    revision++;
    clearTimeout(timer);
    stream?.getTracks().forEach(track => track.stop());
    stream = null;
    video.srcObject = null;
    video.hidden = true;
  }

  function close() {
    stop();
    if (dialog.open) dialog.close();
  }

  function recognize(decode, source, width, height) {
    const scale = Math.min(1,960/Math.max(width,height));
    const w = Math.max(1,Math.round(width*scale)), h = Math.max(1,Math.round(height*scale));
    if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
    const ctx = canvas.getContext("2d",{willReadFrequently:true});
    ctx.drawImage(source,0,0,w,h);
    return decode(ctx.getImageData(0,0,w,h).data,w,h,{inversionAttempts:"attemptBoth"})?.data;
  }

  function found(value) {
    let target;
    try { target = scannedPairingTarget(value,location.href); }
    catch (e) { message("",e.message); return false; }
    close();
    onFound(target);
    return true;
  }

  function paused(text, problem = "") {
    stop();
    preview.hidden = true;
    retry.hidden = false;
    message(text,problem);
  }

  async function start() {
    stop();
    const turn = revision;
    preview.hidden = false;
    retry.hidden = true;
    message("正在打开相机…");
    if (!navigator.mediaDevices?.getUserMedia) {
      paused("","此浏览器无法打开相机。请从相册选图，或手动输入配对码。");
      retry.hidden = true;
      return;
    }
    try {
      const requested = await navigator.mediaDevices.getUserMedia({
        video:{facingMode:{ideal:"environment"},width:{ideal:960}}, audio:false
      });
      if (!current(turn)) { requested.getTracks().forEach(track => track.stop()); return; }
      stream = requested;
      video.srcObject = requested;
      video.hidden = false;
      await video.play();
      const decode = await decoder();
      if (!current(turn)) return;
      message("把对方的配对二维码放入框内。");
      let last = "";
      function scanFrame() {
        if (!current(turn)) return;
        try {
          if (video.readyState >= 2 && video.videoWidth && video.videoHeight) {
            const value = recognize(decode,video,video.videoWidth,video.videoHeight);
            if (value && value !== last) {
              last = value;
              if (found(value)) return;
            }
          }
        } catch {
          paused("","无法从相机识别。可从相册选图，或手动输入配对码。");
          return;
        }
        timer = setTimeout(scanFrame,160);
      }
      scanFrame();
    } catch (e) {
      if (!current(turn)) return;
      paused("",e?.name === "NotAllowedError"
        ? "相机权限未开启。可从相册选图，或手动输入配对码。"
        : "无法打开相机。可从相册选图，或手动输入配对码。");
    }
  }

  async function readPhoto(file) {
    if (!file) return;
    paused("正在识别图片…");
    const turn = revision;
    if (file.size > 20 * 1024 * 1024) {
      message("","图片太大。请选小于 20 MB 的二维码图片。");
      return;
    }
    const source = URL.createObjectURL(file);
    try {
      const img = new Image();
      img.src = source;
      await img.decode();
      const decode = await decoder();
      if (!current(turn)) return;
      const value = recognize(decode,img,img.naturalWidth,img.naturalHeight);
      if (value) found(value);
      else message("","没有识别到二维码。请选一张清晰、完整的二维码图片。");
    } catch {
      if (current(turn)) message("","无法读取这张图片。请换一张图片，或手动输入配对码。");
    } finally { URL.revokeObjectURL(source); }
  }

  const open = () => {
    dialog.showModal();
    $("scan-title").focus();
    void start();
  };
  $("scan-open").addEventListener("click",open);
  $("scan-group").addEventListener("click",open);
  $("close-scan").addEventListener("click",close);
  retry.addEventListener("click",start);
  $("scan-photo").addEventListener("click",() => {
    paused("可选择包含配对二维码的照片或截图。");
    input.click();
  });
  input.addEventListener("change",() => {
    const file = input.files[0];
    input.value = "";
    void readPhoto(file);
  });
  $("scan-manual").addEventListener("click",() => { close(); onManual(); });
  dialog.addEventListener("cancel",event => { event.preventDefault(); close(); });
  window.addEventListener("pagehide",stop);
  document.addEventListener("visibilitychange",() => {
    if (document.hidden && dialog.open && !preview.hidden)
      paused("相机已暂停。回到页面后可重新打开。");
  });
  return close;
}
