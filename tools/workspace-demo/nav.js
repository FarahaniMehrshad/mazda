// Nav: the sidebar. One link per section (Customers, Orders, Products,
// Settings); the open section's link is highlighted. The store name from
// Settings is shown at the top.
import { store } from "./store.js";

export function renderNav(section) {
  document.querySelector('[data-testid="store-name"]').textContent = store.get().settings.storeName;
  for (const a of document.querySelectorAll('[data-testid^="nav-"]')) {
    const active = a.dataset.testid === `nav-${section}`;
    a.classList.toggle("active", active);
    if (active) a.setAttribute("aria-current", "page");
    else a.removeAttribute("aria-current");
  }
}
