export function pairCodeField(input, slots) {
  const cells = [...slots.children];
  const codeChars = value => value.replace(/[\s-]/g,"");
  function paint() {
    const code = codeChars(input.value);
    const segmented = /^[a-z0-9]{0,8}$/i.test(code);
    slots.hidden = !segmented;
    input.parentElement.toggleAttribute("data-slots",segmented);
    if (!segmented) return;
    const start = codeChars(input.value.slice(0,input.selectionStart)).length;
    const end = codeChars(input.value.slice(0,input.selectionEnd)).length;
    const visible = code.toUpperCase().replace(/O/g,"0").replace(/[IL]/g,"1");
    cells.forEach((cell,i) => {
      cell.textContent = visible[i] ?? "";
      cell.toggleAttribute("data-active",i === Math.min(end,7));
      cell.toggleAttribute("data-selected",i >= start && i < end);
    });
  }
  let down;
  input.addEventListener("pointerdown",e=>{ down = e.isPrimary && e.button === 0 && !e.shiftKey ? e.clientX : undefined; });
  input.addEventListener("click",e=>{
    if (slots.hidden || down === undefined || Math.abs(e.clientX-down)>4 || e.detail!==1 || input.selectionStart!==input.selectionEnd) return;
    const i = cells.findIndex(cell=>e.clientX < cell.getBoundingClientRect().right);
    const indices = Array.from(input.value.matchAll(/[a-z0-9]/gi),m=>m.index);
    const cell = cells[i];
    const offset = cell && e.clientX > cell.getBoundingClientRect().left + cell.offsetWidth/2 ? 1 : 0;
    const at = indices[i+offset] ?? input.value.length;
    input.setSelectionRange(at,at);
    paint();
  });
  for (const event of ["focus","select","selectionchange","keyup"]) input.addEventListener(event,paint);
  paint();
  return paint;
}
