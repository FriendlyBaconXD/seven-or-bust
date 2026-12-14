// Seven or Bust! desktop app (Electron shell around the web game).
// Development: load the repo's index.html directly.
// Packaged builds bundle the same files via electron-builder (see package.json "build").
const { app, BrowserWindow, shell } = require('electron');
const path = require('path');
const fs = require('fs');

function firstExisting(candidates) {
  for (const c of candidates) { if (fs.existsSync(c)) return c; }
  return candidates[0];
}
// Packaged/dev (after scripts/prepare.js): ./public/index.html next to main.js
// Dev fallback: repo-root ../../index.html when running electron from the repo layout.
const iconPath = firstExisting([
  path.join(__dirname, 'public', 'icons', 'icon-512.png'),
  path.join(__dirname, '..', '..', 'icons', 'icon-512.png'),
  path.join(__dirname, 'icons', 'icon-512.png')
]);
const gamePath = firstExisting([
  path.join(__dirname, 'public', 'index.html'),
  path.join(__dirname, '..', '..', 'index.html'),
  path.join(__dirname, 'index.html')
]);

let mainWindow = null;

function createWindow() {
  mainWindow = new BrowserWindow({
    width: 1280,
    height: 860,
    minWidth: 900,
    minHeight: 600,
    show: false,
    backgroundColor: '#240046',
    title: 'Seven or Bust!',
    icon: iconPath,
    autoHideMenuBar: true,
    webPreferences: {
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true
    }
  });

  mainWindow.once('ready-to-show', () => mainWindow.show());
  mainWindow.webContents.setWindowOpenHandler(({ url }) => {
    // External links (e.g. GitHub) open in the system browser, never as new app windows.
    if (url.startsWith('http://') || url.startsWith('https://')) shell.openExternal(url);
    return { action: 'deny' };
  });
  mainWindow.loadFile(gamePath);
  mainWindow.on('closed', () => { mainWindow = null; });
}

// Single instance: a second launch focuses the existing window.
if (!app.requestSingleInstanceLock()) {
  app.quit();
} else {
  app.on('second-instance', () => {
    if (mainWindow) {
      if (mainWindow.isMinimized()) mainWindow.restore();
      mainWindow.focus();
    }
  });
  app.whenReady().then(createWindow);
  app.on('activate', () => {
    if (BrowserWindow.getAllWindows().length === 0) createWindow();
  });
  app.on('window-all-closed', () => {
    if (process.platform !== 'darwin') app.quit();
  });
}
