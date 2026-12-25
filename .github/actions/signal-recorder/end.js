// The job has failed: ask the recorder for its record and give it up to 50 seconds, less than its step may take. Never fails, whatever happens.
const fs = require('fs'), wish = `${process.env.RUNNER_TEMP}/signal-recorder`;
process.on('uncaughtException', () => process.exit(0));
fs.writeFileSync(wish, '');
const t = Date.now(), done = `${wish}.done`;
setInterval(() => {
  if (fs.existsSync(done)) console.log(`signal record: upload ended with ${fs.readFileSync(done, 'utf8')}`);
  else if (Date.now() - t < 50000) return;
  else console.log('no signal record');
  process.exit(0); }, 500);
