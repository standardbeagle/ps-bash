// Runs GitHub's own upload action. The job's values are set inside this process, after it was started without them.
const j = JSON.parse(require('fs').readFileSync(0, 'utf8')); Object.assign(process.env, j.env); require(j.bundle);
