const dialog = document.getElementById("confirm-dialog");
let confirming = false;

export function confirmAction(title, message, action) {
  if (confirming) return Promise.resolve(false);
  confirming = true;
  dialog.querySelector("#confirm-title").textContent = title;
  dialog.querySelector("#confirm-message").textContent = message;
  dialog.querySelector("#confirm-action").textContent = action;
  dialog.returnValue = "";
  return new Promise(resolve => {
    dialog.addEventListener("close", () => {
      confirming = false;
      resolve(dialog.returnValue === "confirm");
    }, { once: true });
    dialog.showModal();
  });
}
