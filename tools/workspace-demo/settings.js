// Settings section: the store name (shown at the top of the sidebar), the
// currency prices are shown in (USD, EUR, IRR) and dark mode. Changes apply
// only after Save.
import { store, toast, esc } from "./store.js";

export function renderSettings(view) {
  const s = store.get().settings;
  const wrap = document.createElement("div");
  wrap.dataset.testid = "settings";
  wrap.innerHTML = `
    <h2>Settings</h2>
    <div class="card" style="display: grid; gap: 12px; max-width: 420px">
      <label>Store name <input data-testid="settings-store-name" value="${esc(s.storeName)}" /></label>
      <label>Currency
        <select data-testid="settings-currency">
          ${["USD", "EUR", "IRR"].map((c) => `<option ${s.currency === c ? "selected" : ""}>${c}</option>`).join("")}
        </select>
      </label>
      <label><input type="checkbox" data-testid="settings-dark" ${s.dark ? "checked" : ""} /> Dark mode</label>
      <div><button class="primary" data-testid="settings-save">Save</button></div>
      <div class="muted" data-testid="settings-saved"></div>
    </div>`;
  view.appendChild(wrap);

  wrap.querySelector('[data-testid="settings-save"]').addEventListener("click", () => {
    const storeName = wrap.querySelector('[data-testid="settings-store-name"]').value.trim() || "Shop";
    const currency = wrap.querySelector('[data-testid="settings-currency"]').value;
    const dark = wrap.querySelector('[data-testid="settings-dark"]').checked;
    store.update((d) => {
      d.settings = { storeName, currency, dark };
    });
    toast("Settings saved");
  });
}
