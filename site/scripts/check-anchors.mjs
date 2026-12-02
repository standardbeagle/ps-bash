// After `astro build`: every in-site link with a #fragment must point at an id on the target page.
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join, relative, dirname } from 'node:path';

const dist = new URL('../dist', import.meta.url).pathname;
const walk = (d) => readdirSync(d).flatMap((n) => {
  const p = join(d, n);
  return statSync(p).isDirectory() ? walk(p) : n === 'index.html' ? [p] : [];
});
const pages = walk(dist);
const ids = new Map(pages.map((f) => [relative(dist, dirname(f)),
  new Set([...readFileSync(f, 'utf8').matchAll(/ id="([^"]+)"/g)].map((m) => m[1]))]));
const bad = [];
for (const f of pages) {
  const from = relative(dist, dirname(f));
  for (const m of readFileSync(f, 'utf8').matchAll(/href="(?:\/ps-bash\/([^"#]*?)\/?)?#([^"]+)"/g)) {
    const slug = m[1] ?? from;
    const frag = decodeURIComponent(m[2]);
    if (frag === '_top' || !ids.has(slug)) continue;
    if (!ids.get(slug).has(frag)) bad.push(`${from || '/'} -> /ps-bash/${slug}/#${frag}`);
  }
}
for (const b of bad) console.error(`error: broken anchor ${b}`);
console.log(`check-anchors: ${pages.length} pages, ${bad.length} broken anchors`);
process.exit(bad.length ? 1 : 0);
