// Orders section: a form to place an order (customer, product, quantity) and
// the order list, where each order's status can be changed (pending, shipped,
// cancelled). Placing an order takes the quantity out of the product's stock.
import { store, toast, money, esc } from "./store.js";

export function renderOrders(view) {
  const { customers, products, orders } = store.get();
  const name = (list, id) => list.find((x) => x.id === id)?.name ?? "(deleted)";
  const wrap = document.createElement("div");
  wrap.dataset.testid = "orders";
  wrap.innerHTML = `
    <h2>Orders</h2>
    <div class="card">
      <div class="row">
        <select data-testid="order-customer">
          <option value="">Customer…</option>
          ${customers.map((c) => `<option value="${c.id}">${esc(c.name)}</option>`).join("")}
        </select>
        <select data-testid="order-product">
          <option value="">Product…</option>
          ${products.map((p) => `<option value="${p.id}">${esc(p.name)} (${money(p.price)})</option>`).join("")}
        </select>
        <input data-testid="order-qty" type="number" min="1" value="1" style="width: 80px" />
        <button class="primary" data-testid="order-add">Place order</button>
      </div>
      <div class="error" data-testid="order-error"></div>
    </div>
    <div class="card">
      <table>
        <thead><tr><th>#</th><th>Customer</th><th>Product</th><th>Qty</th><th>Total</th><th>Status</th></tr></thead>
        <tbody>
          ${orders.map((o) => {
            const p = products.find((x) => x.id === o.productId);
            return `
            <tr data-testid="order-row" data-id="${o.id}">
              <td>${o.id}</td>
              <td data-testid="order-row-customer">${esc(name(customers, o.customerId))}</td>
              <td data-testid="order-row-product">${esc(name(products, o.productId))}</td>
              <td data-testid="order-row-qty">${o.qty}</td>
              <td>${p ? money(p.price * o.qty) : "-"}</td>
              <td>
                <select data-testid="order-row-status">
                  ${["pending", "shipped", "cancelled"].map((s) => `<option value="${s}" ${o.status === s ? "selected" : ""}>${s}</option>`).join("")}
                </select>
              </td>
            </tr>`;
          }).join("")}
        </tbody>
      </table>
      ${orders.length === 0 ? '<div class="muted" data-testid="orders-empty">No orders yet.</div>' : ""}
    </div>`;
  view.appendChild(wrap);

  wrap.querySelector('[data-testid="order-add"]').addEventListener("click", () => {
    const customerId = Number(wrap.querySelector('[data-testid="order-customer"]').value);
    const productId = Number(wrap.querySelector('[data-testid="order-product"]').value);
    const qty = Number(wrap.querySelector('[data-testid="order-qty"]').value);
    const err = wrap.querySelector('[data-testid="order-error"]');
    const product = store.get().products.find((p) => p.id === productId);
    if (!customerId) return (err.textContent = "Pick a customer.");
    if (!product) return (err.textContent = "Pick a product.");
    if (!(qty >= 1)) return (err.textContent = "Quantity must be at least 1.");
    if (qty > product.stock) return (err.textContent = `Only ${product.stock} in stock.`);
    store.update((d) => {
      d.orders.push({ id: store.newId(), customerId, productId, qty, status: "pending" });
      d.products.find((p) => p.id === productId).stock -= qty;
    });
    toast("Order placed");
  });

  for (const sel of wrap.querySelectorAll('[data-testid="order-row-status"]')) {
    sel.addEventListener("change", () => {
      const id = Number(sel.closest("tr").dataset.id);
      store.update((d) => {
        d.orders.find((o) => o.id === id).status = sel.value;
      });
      toast(`Order ${id} is ${sel.value}`);
    });
  }
}
