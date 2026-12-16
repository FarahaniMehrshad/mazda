// Table (products): the product list. Sortable by name, price or stock; each
// row's stock can be edited in place (type a number, press Save).
import { store, toast, money, esc } from "./store.js";

let sortBy = "name";

export function renderProductsTable(view) {
  const rows = [...store.get().products].sort((a, b) =>
    sortBy === "name" ? a.name.localeCompare(b.name) : a[sortBy] - b[sortBy]);
  const card = document.createElement("div");
  card.className = "card";
  card.dataset.testid = "products-table";
  card.innerHTML = `
    <div class="row" style="justify-content: space-between; margin-bottom: 8px">
      <span class="muted" data-testid="products-count">${rows.length} products</span>
      <label>Sort by
        <select data-testid="products-sort">
          ${["name", "price", "stock"].map((k) => `<option value="${k}" ${sortBy === k ? "selected" : ""}>${k[0].toUpperCase() + k.slice(1)}</option>`).join("")}
        </select>
      </label>
    </div>
    <table>
      <thead><tr><th>Name</th><th>Price</th><th>Stock</th></tr></thead>
      <tbody>
        ${rows.map((p) => `
          <tr data-testid="product-row" data-id="${p.id}">
            <td data-testid="product-row-name">${esc(p.name)}</td>
            <td data-testid="product-row-price">${money(p.price)}</td>
            <td>
              <input data-testid="product-row-stock" type="number" min="0" value="${p.stock}" style="width: 90px" />
              <button data-testid="product-row-save">Save</button>
            </td>
          </tr>`).join("")}
      </tbody>
    </table>`;
  view.appendChild(card);

  card.querySelector('[data-testid="products-sort"]').addEventListener("change", (e) => {
    sortBy = e.target.value;
    card.remove();
    renderProductsTable(view);
  });
  for (const btn of card.querySelectorAll('[data-testid="product-row-save"]')) {
    btn.addEventListener("click", () => {
      const tr = btn.closest("tr");
      const id = Number(tr.dataset.id);
      const stock = Number(tr.querySelector('[data-testid="product-row-stock"]').value);
      if (!(stock >= 0)) return;
      store.update((d) => {
        d.products.find((p) => p.id === id).stock = stock;
      });
      toast("Stock saved");
    });
  }
}
