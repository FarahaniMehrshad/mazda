// Order details, under the order list: pick an order, then give it a note, a
// priority and gift wrapping, and save. It needs an order to exist first, which
// the Orders section makes; with none it says so and offers nothing to edit.
import { store, toast, esc } from "./store.js";

// The order being edited survives the re-render that every save causes.
let openId = null;

export function renderOrderDetails(view) {
  const { orders, customers } = store.get();
  if (!orders.some((o) => o.id === openId)) openId = null;
  const card = document.createElement("div");
  card.className = "card";
  card.dataset.testid = "order-details";
  const who = (o) => customers.find((c) => c.id === o.customerId)?.name ?? "(deleted)";
  const open = orders.find((o) => o.id === openId);
  const d = open?.details ?? { note: "", priority: "normal", gift: false };

  card.innerHTML = `
    <h3>Order details</h3>
    ${orders.length === 0
      ? '<div class="muted" data-testid="details-empty">No orders yet. Place an order first to add its details.</div>'
      : `
      <div class="row">
        <select data-testid="details-order" aria-label="Order">
          <option value="">Choose an order…</option>
          ${orders.map((o) => `<option value="${o.id}" ${o.id === openId ? "selected" : ""}>#${o.id} · ${esc(who(o))}${o.details?.priority === "high" ? " ★" : ""}</option>`).join("")}
        </select>
      </div>
      ${open ? `
      <div style="margin-top: 12px; display: grid; gap: 10px; max-width: 420px">
        <label>Note<br /><textarea data-testid="details-note" rows="3" style="width: 100%" maxlength="200">${esc(d.note)}</textarea></label>
        <label>Priority
          <select data-testid="details-priority">
            ${["low", "normal", "high"].map((p) => `<option value="${p}" ${d.priority === p ? "selected" : ""}>${p}</option>`).join("")}
          </select>
        </label>
        <label><input type="checkbox" data-testid="details-gift" ${d.gift ? "checked" : ""} /> Gift wrap</label>
        <div class="row">
          <button class="primary" data-testid="details-save">Save details</button>
          <button data-testid="details-close">Close</button>
        </div>
        <div class="error" data-testid="details-error"></div>
      </div>` : ""}`}`;
  view.appendChild(card);

  card.querySelector('[data-testid="details-order"]')?.addEventListener("change", (e) => {
    openId = Number(e.target.value) || null;
    store.update(() => {});
  });
  card.querySelector('[data-testid="details-close"]')?.addEventListener("click", () => {
    openId = null;
    store.update(() => {});
  });
  card.querySelector('[data-testid="details-save"]')?.addEventListener("click", () => {
    const note = card.querySelector('[data-testid="details-note"]').value.trim();
    const priority = card.querySelector('[data-testid="details-priority"]').value;
    const gift = card.querySelector('[data-testid="details-gift"]').checked;
    if (priority === "high" && !note) {
      card.querySelector('[data-testid="details-error"]').textContent = "A high-priority order needs a note.";
      return;
    }
    store.update((data) => {
      data.orders.find((o) => o.id === openId).details = { note, priority, gift };
    });
    toast(`Details of order ${openId} saved`);
  });
}
