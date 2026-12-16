// Products section: a form to add a product (name, price, stock). The product
// list itself is the table below it (products-table.js).
import { store, toast } from "./store.js";

export function renderProducts(view) {
  const wrap = document.createElement("div");
  wrap.dataset.testid = "products";
  wrap.innerHTML = `
    <h2>Products</h2>
    <div class="card">
      <div class="row">
        <input data-testid="product-name" placeholder="Name" />
        <input data-testid="product-price" type="number" min="0" step="0.01" placeholder="Price" style="width: 110px" />
        <input data-testid="product-stock" type="number" min="0" placeholder="Stock" style="width: 110px" />
        <button class="primary" data-testid="product-add">Add product</button>
      </div>
      <div class="error" data-testid="product-error"></div>
    </div>`;
  view.appendChild(wrap);

  wrap.querySelector('[data-testid="product-add"]').addEventListener("click", () => {
    const name = wrap.querySelector('[data-testid="product-name"]').value.trim();
    const price = Number(wrap.querySelector('[data-testid="product-price"]').value);
    const stock = Number(wrap.querySelector('[data-testid="product-stock"]').value || 0);
    const err = wrap.querySelector('[data-testid="product-error"]');
    if (!name) return (err.textContent = "Name is required.");
    if (!(price > 0)) return (err.textContent = "Price must be more than 0.");
    store.update((d) => d.products.push({ id: store.newId(), name, price, stock }));
    toast(`Product ${name} added`);
  });
}
