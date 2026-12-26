const dialog = document.getElementById("confirm-dialog");
let confirming = false;

export function confirmAction(title, message, action, opener) {
  if (confirming) return Promise.resolve(false);
  confirming = true;
  dialog.querySelector("#confirm-title").textContent = title;
  dialog.querySelector("#confirm-message").textContent = message;
  dialog.querySelector("#confirm-action").textContent = action;
  dialog.returnValue = "";
  return new Promise(resolve => {
    dialog.addEventListener("close", () => {
      confirming = false;
      const accepted = dialog.returnValue === "confirm";
      // WebKit doesn't necessarily focus a button on click. The dialog's
      // default focus restoration can otherwise jump back to a search field.
      if (!accepted && opener?.isConnected) opener.focus({preventScroll:true});
      resolve(accepted);
    }, { once: true });
    dialog.showModal();
  });
}
