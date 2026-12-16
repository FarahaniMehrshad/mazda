// Table (customers): the customer list. Sortable by name or city; each row
// has a Delete button. Rows are filtered by the Customers search box.
import { store, esc } from "./store.js";
import { customerSearch } from "./customers.js";

let sortBy = "name";
// The table on screen redraws when the search box changes (one listener for the page).
let redraw = () => {};
document.addEventListener("customers-search", () => redraw());

export function renderCustomersTable(view) {
  const card = document.createElement("div");
  card.className = "card";
  card.dataset.testid = "customers-table";
  view.appendChild(card);

  const draw = () => {
    const q = customerSearch.trim().toLowerCase();
    const rows = store.get().customers
      .filter((c) => !q || `${c.name} ${c.email} ${c.city}`.toLowerCase().includes(q))
      .sort((a, b) => String(a[sortBy]).localeCompare(String(b[sortBy])));
    card.innerHTML = `
      <div class="row" style="justify-content: space-between; margin-bottom: 8px">
        <span class="muted" data-testid="customers-count">${rows.length} customers</span>
        <label>Sort by
          <select data-testid="customers-sort">
            <option value="name" ${sortBy === "name" ? "selected" : ""}>Name</option>
            <option value="city" ${sortBy === "city" ? "selected" : ""}>City</option>
          </select>
        </label>
      </div>
      <table>
        <thead><tr><th>Name</th><th>Email</th><th>City</th><th></th></tr></thead>
        <tbody>
          ${rows.map((c) => `
            <tr data-testid="customer-row" data-id="${c.id}">
              <td data-testid="customer-row-name">${esc(c.name)}</td>
              <td data-testid="customer-row-email">${esc(c.email)}</td>
              <td data-testid="customer-row-city">${esc(c.city)}</td>
              <td><button data-testid="customer-delete">Delete</button></td>
            </tr>`).join("")}
        </tbody>
      </table>`;
    card.querySelector('[data-testid="customers-sort"]').addEventListener("change", (e) => {
      sortBy = e.target.value;
      draw();
    });
    for (const btn of card.querySelectorAll('[data-testid="customer-delete"]')) {
      btn.addEventListener("click", () => {
        const id = Number(btn.closest("tr").dataset.id);
        if (!confirm("Delete this customer?")) return;
        store.update((d) => {
          d.customers = d.customers.filter((c) => c.id !== id);
        });
      });
    }
  };
  draw();
  redraw = draw;
}
