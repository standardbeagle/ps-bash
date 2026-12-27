// Starts the recorder in a session of its own, so that what ends the runner's process group does not end it.
// The job's upload token reaches it through stdin only, never through an environment or a command line.
try {
  const { spawn } = require('child_process'), path = require('path'), fs = require('fs');
  const env = {}, upload = {};
  for (const k of ['PATH', 'HOME', 'RUNNER_TRACKING_ID']) env[k] = process.env[k]; // by the last one the runner ends it with the job
  for (const [k, v] of Object.entries(process.env))
    if (/^(ACTIONS_RUNTIME_TOKEN|ACTIONS_RESULTS_URL|ACTIONS_RUNTIME_URL|GITHUB_(RUN_ID|REPOSITORY|WORKSPACE|SERVER_URL|API_URL|RETENTION_DAYS|JOB|ACTOR|REF|SHA|WORKFLOW)|RUNNER_(TEMP|OS|ARCH))$/.test(k)) upload[k] = v;
  const bundle = path.join(__dirname, '../../../../../_actions/actions/upload-artifact/v4/dist/upload/index.js');
  const wish = path.join(process.env.RUNNER_TEMP, 'signal-recorder'); // end.js asks for the upload there
  const name = `signals-${process.env.INPUT_SUITE}-${process.env.GITHUB_RUN_ATTEMPT}`;
  if (process.platform !== 'darwin' || !upload.ACTIONS_RUNTIME_TOKEN || !fs.existsSync(bundle)) console.log('::notice::no signal recorder: not macOS, or no way to upload');
  else {
    const child = spawn(process.execPath, [path.join(__dirname, 'record.js')], { detached: true, stdio: ['pipe', 'ignore', 'ignore'], env, cwd: env.HOME });
    child.on('error', e => console.log(`::notice::no signal recorder: ${e.message}`));
    child.stdin.on('error', () => {});
    child.stdin.end(JSON.stringify({ upload, bundle, wish, name }), () => { child.unref(); console.log(`signal recorder: ${child.pid}`); });
    setTimeout(() => process.exit(0), 5000).unref();
  }
} catch (e) { console.log(`::notice::no signal recorder: ${e.message}`); }
