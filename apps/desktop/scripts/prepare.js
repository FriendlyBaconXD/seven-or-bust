// Copies the web game into ./public so electron-builder packages it inside the app.
// (Files outside the Electron project dir — ../../index.html etc. — are silently
// dropped by electron-builder's "files" globs, which caused blank packaged builds.)
const fs = require('fs');
const path = require('path');

const here = path.join(__dirname, '..');                 // apps/desktop
const repoRoot = path.join(__dirname, '..', '..', '..'); // repo root
const outDir = path.join(here, 'public');

fs.mkdirSync(outDir, { recursive: true });
for (const f of ['index.html', 'sw.js', 'manifest.webmanifest']) {
  fs.copyFileSync(path.join(repoRoot, f), path.join(outDir, f));
}
fs.cpSync(path.join(repoRoot, 'icons'), path.join(outDir, 'icons'), { recursive: true });
console.log('prepared public/ from', repoRoot);
