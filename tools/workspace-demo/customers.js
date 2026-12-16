// Customers section: a form to add a customer (name, email, city) and a
// search box that filters the customer table below it (customers-table.js).
import { store, toast } from "./store.js";

export let customerSearch = "";

export function renderCustomers(view) {
  const wrap = document.createElement("div");
  wrap.dataset.testid = "customers";
  wrap.innerHTML = `
    <h2>Customers</h2>
    <div class="card">
      <div class="row">
        <input data-testid="customer-name" placeholder="Name" />
        <input data-testid="customer-email" placeholder="Email" />
        <input data-testid="customer-city" placeholder="City" />
        <button class="primary" data-testid="customer-add">Add customer</button>
      </div>
      <div class="error" data-testid="customer-error"></div>
    </div>
    <div class="card row">
      <input data-testid="customer-search" placeholder="Search customers" value="${customerSearch.replace(/"/g, "&quot;")}" />
    </div>`;
  view.appendChild(wrap);

  wrap.querySelector('[data-testid="customer-add"]').addEventListener("click", () => {
    const name = wrap.querySelector('[data-testid="customer-name"]').value.trim();
    const email = wrap.querySelector('[data-testid="customer-email"]').value.trim();
    const city = wrap.querySelector('[data-testid="customer-city"]').value.trim();
    const err = wrap.querySelector('[data-testid="customer-error"]');
    if (!name) return (err.textContent = "Name is required.");
    if (!/^\S+@\S+\.\S+$/.test(email)) return (err.textContent = "Email is not valid.");
    store.update((d) => d.customers.push({ id: store.newId(), name, email, city }));
    toast(`Customer ${name} added`);
  });

  const search = wrap.querySelector('[data-testid="customer-search"]');
  search.addEventListener("input", () => {
    customerSearch = search.value;
    // Only the table re-renders, so the search box keeps focus.
    document.dispatchEvent(new CustomEvent("customers-search"));
  });
}
