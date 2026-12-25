// The recorder itself. Ends with the job (the runner ends what the job left), after 95 minutes, or after its upload.
const { spawn, execFile } = require('child_process'), fs = require('fs'), os = require('os'), path = require('path');
const { upload, bundle, wish, name } = JSON.parse(fs.readFileSync(0, 'utf8'));
const most = 4000, lines = [], t0 = Date.now();
const say = (s, longest = 200) => { lines.push(`${((Date.now() - t0) / 1000).toFixed(1)} ${s.slice(0, longest)}`); if (lines.length > most) lines.splice(0, lines.length - most); };
process.on('uncaughtException', e => say(`recorder: ${e.message}`));
say(`== ${new Date().toISOString()}`);

let cut = '';
const d = spawn('sudo', ['-n', 'dtrace', '-s', path.join(__dirname, 'signals.d')], { stdio: ['ignore', 'pipe', 'pipe'], detached: true });
d.stdout.on('data', b => { const l = (cut + b).split('\n'); cut = l.pop(); for (const x of l) if (x) say(x); });
d.stderr.on('data', b => say(`dtrace: ${b}`));
d.on('error', e => say(`dtrace: ${e.message}`));
d.on('exit', c => say(`dtrace ended: ${c}`));

let agent = 0, gone = 0, sending = false;
function group() { // who is in the agent's process group; its pid also tells when it is gone. ucomm: the kernel's name, never an argument
  execFile('ps', ['-axo', 'pid=,ppid=,pgid=,ucomm='], { maxBuffer: 1 << 24, timeout: 10000 }, (e, out) => {
    const all = (out || '').split('\n').map(l => l.trim().match(/^(\d+)\s+(\d+)\s+(\d+)\s+(.*)$/)).filter(Boolean).map(m => ({ pid: +m[1], parent: m[2], group: m[3], name: path.basename(m[4]) }));
    const a = all.find(p => p.name === 'Runner.Listener');
    if (!a) return;
    agent ||= a.pid;
    say(`agent's group ${a.group}: ${all.filter(p => p.group === a.group).map(p => `${p.name} ${p.pid}<${p.parent}`).join(', ')}`, 4000); }); }
group(); setInterval(group, 15000);

function send(why) {
  if (sending) return; sending = true;
  say(`== upload: ${why}`);
  setTimeout(() => { // what the end itself caused
    const text = lines.join('\n') + '\n', file = path.join(os.homedir(), `${name}.txt`);
    if (text.includes(upload.ACTIONS_RUNTIME_TOKEN)) process.exit(1);
    fs.writeFileSync(file, text);
    let left = 3; // a try that was cut off may have taken its name, so each has its own; all three fit into what end.js waits
    (function once() {
      const c = spawn(process.execPath, [path.join(__dirname, 'upload.js')], { stdio: ['pipe', 'ignore', 'ignore'] }), stop = setTimeout(() => c.kill('SIGKILL'), 12000);
      c.stdin.on('error', () => {});
      c.stdin.end(JSON.stringify({ bundle, env: { ...upload, INPUT_NAME: `${name}-${why}-${4 - left}`, INPUT_PATH: file, 'INPUT_IF-NO-FILES-FOUND': 'warn', 'INPUT_RETENTION-DAYS': '30', 'INPUT_COMPRESSION-LEVEL': '6', INPUT_OVERWRITE: 'false', 'INPUT_INCLUDE-HIDDEN-FILES': 'false' } }));
      c.on('exit', code => { clearTimeout(stop); if (code !== 0 && --left) return void setTimeout(once, 3000); try { fs.writeFileSync(`${wish}.done`, String(code)); } catch { } process.exit(0); });
    })(); }, 3000); }

setInterval(() => {
  if (fs.existsSync(wish)) return send('failed');
  if (!agent) return;
  try { process.kill(agent, 0); gone = 0; } catch (e) { if (e.code === 'ESRCH' && ++gone === 3) send('lost'); } }, 1000);
setTimeout(() => process.exit(0), 95 * 60000);
