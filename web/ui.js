import { icon } from "./icons.js";

export const $ = id => document.getElementById(id);
export const hidden = (id, value) => { $(id).hidden = value; };
export const text = (id, value) => {
  const node = $(id);
  if (node.textContent !== value) node.textContent = value;
};
let feedbackTimer;
function dismissFeedback() {
  clearTimeout(feedbackTimer);
  text("feedback","");
  for (const event of ["input","keydown","pointerdown"]) document.removeEventListener(event,dismissFeedback,true);
}
export function toast(message) {
  text("feedback",message);
  clearTimeout(feedbackTimer);
  for (const event of ["input","keydown","pointerdown"]) document.addEventListener(event,dismissFeedback,true);
  feedbackTimer = setTimeout(dismissFeedback,3100);
}

export function addButton(parent,label,fn,primary = false,glyph) {
  const button = document.createElement("button");
  button.type = "button";
  if (glyph) button.append(icon(glyph));
  button.append(label);
  if (primary) button.className = "primary";
  button.addEventListener("click",fn);
  parent.append(button);
  return button;
}

// Use real fragment links so back/forward navigation and the install deep link
// keep working. On phones the same links form a compact bottom bar.
export function trackNavigation() {
  const links = [...document.querySelectorAll(".shortcuts a, .nav-download")];
  const mobile = matchMedia("(max-width: 820px)");
  let queued = false;
  function paint() {
    queued = false;
    let active;
    const target = links.find(link=>link.hash === location.hash);
    if (mobile.matches) {
      const threshold = Math.min(innerHeight * .36,220);
      active = links.findLast(link=>$(link.hash.slice(1)).getBoundingClientRect().top <= threshold);
      // Short sections at the foot of the page cannot always scroll to the top.
      const top = target && $(target.hash.slice(1)).getBoundingClientRect().top;
      if (top >= 55 && top < innerHeight - 90 && innerHeight + scrollY >= document.documentElement.scrollHeight - 2)
        active = target;
    } else if (target) {
      // On wide displays two columns share the same height. Highlight only
      // the user's chosen anchor while it is visible, not the adjacent card.
      const top = $(target.hash.slice(1)).getBoundingClientRect().top;
      if (top >= 0 && top < innerHeight - 30) active = target;
    }
    for (const link of links) {
      if (link === active) link.setAttribute("aria-current","true");
      else link.removeAttribute("aria-current");
    }
  }
  function schedule() {
    if (!queued) requestAnimationFrame(paint);
    queued = true;
  }
  for (const event of ["resize","hashchange","scroll"]) window.addEventListener(event,schedule,{passive:true});
  new ResizeObserver(schedule).observe($("devices"));
  schedule();
}
