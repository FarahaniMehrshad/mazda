# Workspace demo app

A small shop back office for trying **workspaces** end to end. Each section lives in its own file, so each can become its own signature:

| File | Signature | Workspace |
|------|-----------|-----------|
| `nav.js` (with `index.html`) | Nav | Shop |
| `customers.js` | Customers | Shop / Sales |
| `customers-table.js` | Table | Shop / Sales |
| `orders.js` | Orders | Shop / Sales |
| `order-details.js` | Order details | Shop / Sales / Order handling |
| `products.js` | Products | Shop / Catalog |
| `products-table.js` | Table | Shop / Catalog |
| `settings.js` | Settings | Shop / Admin |

The two signatures named "Table" are deliberate: a workspace run must keep them apart (`Sales_Table`, `Catalog_Table`).

Only the open section is in the page (hash routes `#/customers`, `#/orders`, `#/products`, `#/settings`), so a workspace run has to navigate to a section that is not on screen.

## Run it

```bash
npx http-server tools/workspace-demo -p 5300 -c-1
```

Then open `http://localhost:5300/` in the Chrome that Mazda is attached to. Data is kept in `localStorage`; open `http://localhost:5300/?reset` to start over.

Open `http://localhost:5300/?empty#/orders` to start with no customers and no orders. Order details then has nothing to edit until an order is placed, which is how to try **reusing functions while learning**: put a signature "Order details" (learned automatically, no source needed) in a workspace "Order handling" under Sales. Its explorer should make a customer and an order with `Customers.AddCustomer` and `Orders.PlaceOrder` instead of learning them again, then explore the details.
