'use strict';
const fs = require('node:fs');
const { createHash } = require('node:crypto');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const backend = path.resolve(__dirname, '..');
const frontend = path.resolve(backend, '..', 'vovinam-frontend');
const bin = path.join(backend, 'bin');
const work = path.join(bin, '.vovinam-publish-work');
const project = path.join(work, 'project');
const staged = path.join(work, 'release');
const output = path.join(bin, 'publish');
const backups = path.join(work, 'previous');
const undo = [];

function run(command, args, cwd) {
  const result = spawnSync(command, args, { cwd, stdio: 'inherit' });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(command + ' failed (' + (result.signal || result.status) + ')');
}

function entries(dir) {
  return fs.readdirSync(dir, { withFileTypes: true });
}

function requireFile(file) {
  const stat = fs.statSync(file);
  if (!stat.isFile() || stat.size === 0) {
    throw new Error('Thieu file hoac file rong: ' + file);
  }
}

// Bản Windows x64 dùng engine tại chỗ. Không cài dịch vụ Firebird trên máy thi đấu.
function stageFirebird() {
  const name = 'Firebird-5.0.4.1812-0-windows-x64.zip';
  const checksum = '01e844fce4d5f53272a76205dbc3a1ba4b782ab8e8eadcd808cdbccd9ce13b72';
  const url = 'https://github.com/FirebirdSQL/firebird/releases/download/v5.0.4/' + name;
  const kit = path.join(bin, name);
  const temp = path.join(work, name);
  if (!fs.existsSync(kit)) {
    console.log('Tai bo Firebird Embedded 5.0.4. Co the dat truoc file tai ' + kit);
    run(process.platform === 'win32' ? 'curl.exe' : 'curl',
      ['--fail', '--location', '--retry', '2', '--proto', '=https', '--output', temp, url], work);
  }
  const zip = fs.existsSync(kit) ? kit : temp;
  if (createHash('sha256').update(fs.readFileSync(zip)).digest('hex') !== checksum)
    throw new Error('Sai SHA-256. Kiem tra lai file ' + zip);
  if (zip === temp) fs.renameSync(temp, kit);

  const unpacked = path.join(work, 'native');
  fs.mkdirSync(unpacked);
  if (process.platform === 'win32') run('tar.exe', ['-xf', kit], unpacked);
  else run('unzip', ['-q', kit], unpacked);
  const target = path.join(staged, 'firebird');
  fs.mkdirSync(target);
  for (const name of ['fbclient.dll', 'firebird.msg', 'gbak.exe', 'ib_util.dll', 'zlib1.dll',
    'icuuc63.dll', 'icuin63.dll', 'icudt63.dll', 'icudt63l.dat', 'msvcp140.dll',
    'msvcp140_1.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'IPLicense.txt', 'IDPLicense.txt',
    'plugins/engine13.dll', 'intl', 'tzdata']) {
    const dest = path.join(target, name);
    fs.mkdirSync(path.dirname(dest), { recursive: true });
    fs.cpSync(path.join(unpacked, name), dest, { recursive: true });
  }
  fs.writeFileSync(path.join(target, 'firebird.conf'), 'Providers = Engine13\r\n');
  fs.writeFileSync(path.join(staged, 'firebird.enabled'), '5.0.4');
}

function build() {
  console.log('1. Build frontend');
  if (process.platform === 'win32') run('cmd.exe', ['/d', '/c', 'npm run build'], frontend);
  else run('npm', ['run', 'build'], frontend);
  const dist = path.join(frontend, 'dist');
  requireFile(path.join(dist, 'index.html'));

  console.log('2. Stage backend va giao dien');
  fs.mkdirSync(project);
  const skip = new Set(['bin', 'obj', '.git', '.vs', 'wwwroot', 'logs', 'node_modules', 'appsettings.local.json']);
  for (const entry of entries(backend)) {
    if (skip.has(entry.name.toLowerCase()) || /^(vovinam\.(db|fdb)($|-)|firebird\.active$|pending-presses$|backups$)/i.test(entry.name)) continue;
    fs.cpSync(path.join(backend, entry.name), path.join(project, entry.name), { recursive: true });
  }
  const web = path.join(project, 'wwwroot');
  fs.mkdirSync(web);
  for (const entry of entries(dist)) {
    if (entry.name.toLowerCase() === 'uploads') continue;
    fs.cpSync(path.join(dist, entry.name), path.join(web, entry.name), { recursive: true });
  }

  for (const name of ['vdv-nam.jpg', 'vdv-nu.jpg']) {
    const source = path.join(backend, 'wwwroot', name);
    if (fs.existsSync(source)) fs.copyFileSync(source, path.join(web, name));
  }

  console.log('3. Publish win-x64 vao thu muc tam');
  run('dotnet', ['publish', 'vovinam-backend.csproj', '-c', 'Release', '-o', staged,
    '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true'], project);
  requireFile(path.join(staged, 'vovinam-backend.exe'));
  requireFile(path.join(staged, 'wwwroot', 'index.html'));
  stageFirebird();
}

function ensureDir(dir) {
  if (fs.existsSync(dir)) {
    if (!fs.statSync(dir).isDirectory()) throw new Error('Can thu muc: ' + dir);
    return;
  }
  fs.mkdirSync(dir);
  undo.push(() => fs.rmdirSync(dir));
}

// Seed only missing uploads. Existing files belong to the running tournament.
function seedUploads(source, dest) {
  if (!fs.existsSync(source)) return;
  ensureDir(dest);
  for (const entry of entries(source)) {
    const from = path.join(source, entry.name), to = path.join(dest, entry.name);
    if (entry.isDirectory()) seedUploads(from, to);
    else if (!fs.existsSync(to)) {
      fs.copyFileSync(from, to, fs.constants.COPYFILE_EXCL);
      undo.push(() => fs.unlinkSync(to));
    }
  }
}

function installEntry(from, to) {
  if (fs.existsSync(to)) {
    const previous = path.join(backups, path.relative(output, to));
    fs.mkdirSync(path.dirname(previous), { recursive: true });
    fs.renameSync(to, previous);
    undo.push(() => fs.renameSync(previous, to));
  }
  fs.renameSync(from, to);
  undo.push(() => fs.renameSync(to, from));
}

function install() {
  fs.mkdirSync(backups);
  ensureDir(output);
  const web = path.join(output, 'wwwroot');
  ensureDir(web);
  seedUploads(path.join(backend, 'wwwroot', 'uploads'), path.join(web, 'uploads'));
  for (const entry of entries(staged)) {
    if (/^(wwwroot|logs)$/i.test(entry.name) || /^(vovinam\.(db|fdb)($|-)|firebird\.active$|pending-presses$|backups$)/i.test(entry.name)) continue;
    // Không thay mật khẩu, khóa JWT hoặc cổng đã cấu hình riêng tại máy chủ.
    if (/^appsettings(?:\.[^.]+)?\.json$/i.test(entry.name) && fs.existsSync(path.join(output, entry.name))) continue;
    installEntry(path.join(staged, entry.name), path.join(output, entry.name));
  }
  const stagedWeb = path.join(staged, 'wwwroot');
  for (const entry of entries(stagedWeb)) {
    if (/^(uploads|index\.html)$/i.test(entry.name)) continue;
    installEntry(path.join(stagedWeb, entry.name), path.join(web, entry.name));
  }
  installEntry(path.join(stagedWeb, 'index.html'), path.join(web, 'index.html'));
}

function main() {
  fs.mkdirSync(bin, { recursive: true });
  try { fs.mkdirSync(work); } catch (error) {
    if (error.code !== 'EEXIST') throw error;
    throw new Error('Da co phien build hoac du lieu can khoi phuc tai: ' + work);
  }
  let cleanup = true;
  try {
    build();
    install();
    console.log('Da publish: ' + path.join(output, 'vovinam-backend.exe'));
  } catch (error) {
    for (const restore of undo.reverse()) {
      try { restore(); } catch (rollbackError) {
        cleanup = false;
        console.error('Khoi phuc that bai:', rollbackError.message);
      }
    }
    if (!cleanup) console.error('Giu ban cu de khoi phuc tai:', backups);
    throw error;
  } finally {
    if (cleanup) {
      try { fs.rmSync(work, { recursive: true, force: true }); }
      catch (error) { console.warn('Chua don duoc thu muc tam:', work, error.message); }
    }
  }
}

try { main(); } catch (error) { console.error(error.message); process.exitCode = 1; }
