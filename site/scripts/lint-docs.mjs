// Docs lint: catches the drift the docs reviews found, before a deploy.
// Run: node scripts/lint-docs.mjs   (also runs as part of `npm run build`)
// Errors fail the build; warnings are printed only.
import { readFileSync, readdirSync, statSync, existsSync } from 'node:fs';
import { join, relative } from 'node:path';

const root = new URL('..', import.meta.url).pathname;
const docsDir = join(root, 'src/content/docs');
const errors = [];
const warnings = [];

function walk(dir) {
  return readdirSync(dir).flatMap((n) => {
    const p = join(dir, n);
    return statSync(p).isDirectory() ? walk(p) : /\.mdx?$/.test(n) ? [p] : [];
  });
}

const files = walk(docsDir);
const slugs = new Set(
  files.map((f) => relative(docsDir, f).replace(/\.mdx?$/, '').replace(/(^|\/)index$/, '')),
);

// Text a reader sees: drop fenced code blocks, inline code, and import lines.
function prose(body) {
  return body
    .replace(/^(```|~~~)[^\n]*\n[\s\S]*?^\1\s*$/gm, '')
    .replace(/`[^`\n]*`/g, '')
    .replace(/^import .*$/gm, '');
}

const slop = [
  /\bseamless(ly)?\b/i, /\beffortless(ly)?\b/i, /\bgame[- ]changer\b/i, /\bno learning curve\b/i,
  /\bpower move\b/i, /\bmost praised\b/i, /\bblazing(ly)?\b/i, /\bsupercharge/i, /\bunleash/i,
  /\bin this guide,? we will\b/i,
];

// Examples the code cannot produce (see docs reviews, 2026-11).
// A page may show one on purpose: put {/* lint-ignore: <id> */} in it.
const knownBad = [
  ['ps-cpu-sort', /ps aux \| sort -k3/, '`ps` reports %CPU as 0.0; sort by memory (`--sort=-rss`) instead'],
  ['ps-cpu-value', /\.CPU\s*(-gt|-lt|#\s*\d)/, '`ps` reports %CPU as 0.0; do not show CPU values'],
  ['grep-dot-ps1', /grep '\.ps1'/, "regex '.ps1' matches any character before ps1; use '\\.ps1$'"],
  ['xargs-rm', /xargs rm -f(?! --)/, 'unsafe with spaces in names; use find -print0 | xargs -0 -r rm -f --'],
  ['win-install-path', /USERPROFILE[\\/]+\.local[\\/]+bin[\\/]+ps-bash/, 'install.ps1 installs to %LOCALAPPDATA%\\ps-bash, not ~\\.local\\bin'],
  ['overflow-lifetime', /overflow host[^.]*exits when the command ends/i, 'overflow hosts are warm slots that exit after 60 s idle'],
  ['bash-version-0x', /0\.x\.0\(1\)-release/, 'BASH_VERSION in ps-bash is 5.2.x, not 0.x'],
];

// One source for numbers repeated across pages: src/data/facts.json. A page imports it
// (`import F from '.../data/facts.json'`) and writes {F.name}; a hard-coded copy is an error.
const facts = JSON.parse(readFileSync(join(root, 'src/data/facts.json'), 'utf8'));
const factCopies = [
  [`${facts.shellZipMB} MB zipped`, 'shellZipMB'],
  [`${facts.shellUnpackedMB} MB unpacked`, 'shellUnpackedMB'],
  [`${facts.moduleInstalledMB} MB installed`, 'moduleInstalledMB'],
  [`${facts.moduleDownloadMB} MB download`, 'moduleDownloadMB'],
  [`${facts.coldStartSeconds} s`, 'coldStartSeconds'],
  [`${facts.coldStartSeconds} seconds`, 'coldStartSeconds'],
  [`${facts.hostIdleMinutes} minutes by default`, 'hostIdleMinutes'],
  [`${facts.hostIdleMinutes} idle minutes`, 'hostIdleMinutes'],
  [`${facts.hostIdleMinutes} minutes with no`, 'hostIdleMinutes'],
  [`${facts.hostAnchorGraceSeconds} seconds after`, 'hostAnchorGraceSeconds'],
];
const srcRoot = join(root, '../src');
const sourceChecks = [
  ['hostIdleMinutes', 'PsBash.Core/Runtime/Ipc/HostIdleWindow.cs', /DefaultSecs\s*=\s*(\d+)/, (v) => v / 60],
  ['hostAnchorGraceSeconds', 'PsBash.Host/Server/SessionAnchorWatcher.cs', /Grace\s*=\s*TimeSpan\.FromSeconds\((\d+)\)/, (v) => v],
];
for (const [key, file, re, conv] of sourceChecks) {
  const m = readFileSync(join(srcRoot, file), 'utf8').match(re);
  if (!m) errors.push(`facts.json: cannot find ${key} in src/${file}`);
  else if (conv(Number(m[1])) !== facts[key])
    errors.push(`facts.json: ${key} is ${facts[key]} but src/${file} says ${conv(Number(m[1]))}`);
}

for (const f of files) {
  const rel = relative(root, f);
  const src = readFileSync(f, 'utf8');
  const m = src.match(/^---\n([\s\S]*?)\n---\n?([\s\S]*)$/);
  if (!m) { errors.push(`${rel}: missing frontmatter`); continue; }
  const [, fm, body] = m;
  const title = fm.match(/^title:\s*(.+)$/m)?.[1];
  const desc = fm.match(/^description:\s*["']?(.+?)["']?\s*$/m)?.[1];
  if (!title) errors.push(`${rel}: frontmatter has no title`);
  if (!desc) errors.push(`${rel}: frontmatter has no description`);
  else if (desc.length < 70 || desc.length > 175)
    warnings.push(`${rel}: description is ${desc.length} chars (aim for 120-160)`);

  const text = prose(body);
  if (/^# /m.test(text)) errors.push(`${rel}: H1 in body (Starlight renders the title as the H1)`);
  for (const re of slop) {
    const hit = text.match(re);
    if (hit) errors.push(`${rel}: filler phrase "${hit[0]}"`);
  }
  for (const [id, re, why] of knownBad) {
    if (re.test(body) && !body.includes(`lint-ignore: ${id}`)) errors.push(`${rel}: [${id}] ${why}`);
  }
  for (const [, slug] of body.matchAll(/\]\(\/ps-bash\/([^)#\s]*?)\/?(?:#[^)]*)?\)/g)) {
    if (!slugs.has(slug)) errors.push(`${rel}: broken link /ps-bash/${slug}/`);
  }
  for (const [, slug] of body.matchAll(/link:\s*\/ps-bash\/([^#\s]*?)\/?\s*$/gm)) {
    if (!slugs.has(slug)) errors.push(`${rel}: broken hero link /ps-bash/${slug}/`);
  }
  for (const [copy, key] of factCopies)
    if (text.includes(copy)) errors.push(`${rel}: "${copy}" is in src/data/facts.json; write {F.${key}}`);
  if (/\bv?0\.\d+\.\d+\b/.test(text) && !rel.endsWith('upgrading.mdx'))
    warnings.push(`${rel}: mentions a release version; evergreen pages should not need one`);
}

const readme = readFileSync(join(root, '../README.md'), 'utf8');
for (const m of readme.matchAll(/(\d+(?:\.\d+)?) MB unpacked/g))
  if (Number(m[1]) !== facts.shellUnpackedMB) errors.push(`README.md: ${m[0]}, but facts.json says ${facts.shellUnpackedMB} MB`);
for (const m of readme.matchAll(/(\d+(?:\.\d+)?) MB module/g))
  if (Number(m[1]) !== facts.moduleInstalledMB) errors.push(`README.md: ${m[0]}, but facts.json says ${facts.moduleInstalledMB} MB`);
for (const [id, re, why] of knownBad) if (re.test(readme)) errors.push(`README.md: [${id}] ${why}`);
for (const [, slug] of readme.matchAll(/dev\.standardbeagle\.com\/ps-bash\/([^)#\s]*?)\/?(?:#[^)]*)?\)/g)) {
  if (slug && !slugs.has(slug)) errors.push(`README.md: broken link /ps-bash/${slug}/`);
}

const config = readFileSync(join(root, 'astro.config.mjs'), 'utf8');
if (/noindex/.test(config)) errors.push('astro.config.mjs: noindex hides the site from search engines');
for (const [, slug] of config.matchAll(/slug:\s*'([^']+)'/g)) {
  if (!slugs.has(slug)) errors.push(`astro.config.mjs: sidebar slug '${slug}' has no page`);
}
if (!existsSync(join(root, 'public/og-card.png'))) errors.push('public/og-card.png is missing (og:image)');

for (const w of warnings) console.warn(`warning: ${w}`);
for (const e of errors) console.error(`error: ${e}`);
console.log(`lint-docs: ${files.length} pages, ${errors.length} errors, ${warnings.length} warnings`);
process.exit(errors.length ? 1 : 0);
