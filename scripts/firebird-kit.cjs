'use strict';
const fs = require('node:fs');
const { createHash } = require('node:crypto');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const bin = path.resolve(__dirname, '..', 'bin');
const name = 'Firebird-5.0.4.1812-0-windows-x64.zip';
const checksum = '01e844fce4d5f53272a76205dbc3a1ba4b782ab8e8eadcd808cdbccd9ce13b72';
const url = 'https://github.com/FirebirdSQL/firebird/releases/download/v5.0.4/' + name;

function run(command, args, cwd) {
  const result = spawnSync(command, args, { cwd, stdio: 'inherit' });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(command + ' failed (' + (result.signal || result.status) + ')');
}

// Giải nén bộ Firebird Windows x64 đầy đủ vào thư mục chưa có. Gói tải về được giữ trong bin.
function unpackFirebird(target) {
  fs.mkdirSync(bin, { recursive: true });
  const kit = path.join(bin, name);
  const temp = kit + '.tmp';
  if (!fs.existsSync(kit)) {
    console.log('Tai bo Firebird Embedded 5.0.4. Co the dat truoc file tai ' + kit);
    run(process.platform === 'win32' ? 'curl.exe' : 'curl',
      ['--fail', '--location', '--retry', '2', '--proto', '=https', '--output', temp, url], bin);
  }
  const zip = fs.existsSync(kit) ? kit : temp;
  if (createHash('sha256').update(fs.readFileSync(zip)).digest('hex') !== checksum)
    throw new Error('Sai SHA-256. Kiem tra lai file ' + zip);
  if (zip === temp) fs.renameSync(temp, kit);

  fs.mkdirSync(target);
  // tar của Git Bash không đọc được zip, dùng bản có sẵn của Windows.
  if (process.platform === 'win32') run(path.join(process.env.SystemRoot, 'System32', 'tar.exe'), ['-xf', kit], target);
  else run('unzip', ['-q', kit], target);
  fs.writeFileSync(path.join(target, 'firebird.conf'), 'Providers = Engine13\r\n');
}

module.exports = { unpackFirebird };

// Chạy trực tiếp để chuẩn bị bin/firebird cho dotnet run.
if (require.main === module) {
  const target = path.join(bin, 'firebird');
  if (fs.existsSync(target)) console.log('Da co ' + target);
  else {
    try {
      unpackFirebird(target);
      console.log('Da chuan bi ' + target);
    } catch (error) {
      fs.rmSync(target, { recursive: true, force: true });
      console.error(error.message);
      process.exitCode = 1;
    }
  }
}
