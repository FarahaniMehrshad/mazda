/**
 * "AddCard" → "Add card", for people who do not read code. A qualified name
 * from a workspace run or a dependency ("Orders.AddOrder") reads as
 * "Add order · Orders".
 */
export function humanName(name: string): string {
  const dot = name.lastIndexOf(".");
  if (dot > 0 && dot < name.length - 1) return `${words(name.slice(dot + 1))} · ${words(name.slice(0, dot))}`;
  return words(name);
}

function words(name: string): string {
  const words = name
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .replace(/([A-Z]+)([A-Z][a-z])/g, "$1 $2")
    .replace(/_/g, " ")
    .trim()
    .split(/\s+/);
  return words.map((w, i) => (i === 0 ? w : /^[A-Z]{2,}$/.test(w) ? w : w.toLowerCase())).join(" ");
}
