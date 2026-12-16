// Shell: the sidebar (nav.js) and a hash router that shows one section at a time.
// Sections that are not shown are not in the page at all.
import { store } from "./store.js";
import { renderNav } from "./nav.js";
import { renderCustomers } from "./customers.js";
import { renderCustomersTable } from "./customers-table.js";
import { renderOrders } from "./orders.js";
import { renderOrderDetails } from "./order-details.js";
import { renderProducts } from "./products.js";
import { renderProductsTable } from "./products-table.js";
import { renderSettings } from "./settings.js";

const routes = {
  customers: (view) => {
    renderCustomers(view);
    renderCustomersTable(view);
  },
  orders: (view) => {
    renderOrders(view);
    renderOrderDetails(view);
  },
  products: (view) => {
    renderProducts(view);
    renderProductsTable(view);
  },
  settings: renderSettings,
};

function render() {
  const section = (location.hash.replace(/^#\/?/, "") || "customers").split("?")[0];
  const view = document.getElementById("view");
  view.innerHTML = "";
  view.dataset.section = section;
  (routes[section] ?? routes.customers)(view);
  renderNav(section);
  document.body.classList.toggle("dark", !!store.get().settings.dark);
}

window.addEventListener("hashchange", render);
store.subscribe(render);
render();
