const dialog = document.getElementById("confirm-dialog");
const list = document.getElementById("confirm-items");
let confirming = false;

export function confirmAction(title, message, action, opener, items = []) {
  if (confirming) return Promise.resolve(false);
  confirming = true;
  dialog.querySelector("#confirm-title").textContent = title;
  dialog.querySelector("#confirm-message").textContent = message;
  dialog.querySelector("#confirm-action").textContent = action;
  const rows = document.createDocumentFragment();
  for (const {name,detail} of items) {
    const row = document.createElement("li");
    const label = document.createElement("bdi");
    label.textContent = name;
    row.append(label);
    if (detail) {
      const info = document.createElement("small");
      info.textContent = detail;
      row.append(info);
    }
    rows.append(row);
  }
  list.replaceChildren(rows);
  list.hidden = !items.length;
  dialog.returnValue = "";
  return new Promise(resolve => {
    dialog.addEventListener("close", () => {
      confirming = false;
      list.replaceChildren();
      const accepted = dialog.returnValue === "confirm";
      // WebKit doesn't necessarily focus a button on click. The dialog's
      // default focus restoration can otherwise jump back to a search field.
      if (!accepted && opener?.isConnected) opener.focus({preventScroll:true});
      resolve(accepted);
    }, { once: true });
    dialog.showModal();
    list.scrollTop = 0;
  });
}
