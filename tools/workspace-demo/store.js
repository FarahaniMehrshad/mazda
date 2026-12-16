// Data for the demo shop, kept in localStorage. Open the page with ?reset to start over.
const KEY = "workspace-demo";

const seed = () => ({
  nextId: 100,
  customers: [
    { id: 1, name: "Ali Rezaei", email: "ali@example.com", city: "Shiraz" },
    { id: 2, name: "Mina Karimi", email: "mina@example.com", city: "Isfahan" },
  ],
  products: [
    { id: 10, name: "Notebook", price: 4.5, stock: 120 },
    { id: 11, name: "Pen", price: 1.2, stock: 500 },
    { id: 12, name: "Backpack", price: 39, stock: 12 },
  ],
  orders: [{ id: 50, customerId: 1, productId: 12, qty: 1, status: "pending" }],
  settings: { storeName: "Shop", currency: "USD", dark: false },
});

const params = new URLSearchParams(location.search);
if (params.has("reset") || params.has("empty")) localStorage.removeItem(KEY);
// ?empty starts with no customers and no orders (products stay), to learn what needs them made first.
if (params.has("empty")) localStorage.setItem(KEY, JSON.stringify({ ...seed(), customers: [], orders: [] }));

let data = JSON.parse(localStorage.getItem(KEY) || "null") || seed();
const listeners = new Set();

export const store = {
  get: () => data,
  update(fn) {
    fn(data);
    localStorage.setItem(KEY, JSON.stringify(data));
    listeners.forEach((l) => l());
  },
  newId: () => {
    const id = data.nextId++;
    localStorage.setItem(KEY, JSON.stringify(data));
    return id;
  },
  subscribe: (l) => listeners.add(l),
};

export function toast(text) {
  const el = document.createElement("div");
  el.className = "toast";
  el.dataset.testid = "toast";
  el.textContent = text;
  document.body.appendChild(el);
  setTimeout(() => el.remove(), 2500);
}

export function money(value) {
  const { currency } = data.settings;
  const sym = { USD: "$", EUR: "€", IRR: "﷼" }[currency] ?? "";
  return `${sym}${Number(value).toFixed(2)}`;
}

export const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" })[c]);
