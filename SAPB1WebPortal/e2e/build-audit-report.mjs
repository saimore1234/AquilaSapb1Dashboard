// Builds the case table of MANUFACTURING_E2E_TEST_REPORT.md from the Playwright JSON of tests/manufacturing-audit.spec.ts.
// Nothing is typed by hand: PASS / FAIL / BLOCKED come from the run, "actual result" from what each case recorded.
//   node build-audit-report.mjs <results.json> <out-table.md> [<out-summary.json>]
import { readFileSync, writeFileSync } from 'node:fs';
const [, , input, output, summaryOut] = process.argv;
const data = JSON.parse(readFileSync(input, 'utf8'));
const clean = (t) => (t ?? '').replace(/\u001b\[[0-9;]*m/g, '');
const cell = (t) => clean(t).replace(/\|/g, '\\|').replace(/\r?\n/g, ' ').trim();

const rows = [];
const walk = (suite) => {
  for (const spec of suite.specs ?? []) {
    if (!/manufacturing-audit/.test(spec.file ?? suite.file ?? '')) continue;
    const t = spec.tests[0]; const r = t.results[t.results.length - 1];
    const meta = JSON.parse(t.annotations.find((a) => a.type === 'meta')?.description ?? '{}');
    const actual = t.annotations.filter((a) => a.type === 'actual').map((a) => a.description).join(' ; ');
    const status = r.status === 'passed' ? 'PASS' : r.status === 'skipped' ? 'BLOCKED' : 'FAIL';
    const err = clean(r.error?.message ?? '').split('\n').filter(Boolean).slice(0, 4).join(' ');
    const shots = (r.attachments ?? []).filter((a) => a.name === 'screenshot').map((a) => a.path?.split(/[\\/]test-results[\\/]/).pop());
    rows.push({ ...meta, status: status === 'FAIL' && meta.unclear ? 'FAIL' : status, actual, err, shots, durationMs: r.duration });
  }
  for (const s of suite.suites ?? []) walk(s);
};
for (const s of data.suites) walk(s);
rows.sort((a, b) => a.id.localeCompare(b.id, undefined, { numeric: true }));
const order = ['A', 'B', 'C', 'D', 'E', 'F', 'G', 'H', 'I', 'J', 'K'];
rows.sort((a, b) => order.indexOf(a.id[0]) - order.indexOf(b.id[0]) || a.id.localeCompare(b.id, undefined, { numeric: true }));

const lines = ['| ID | Module | Scenario | Steps performed | Expected | Actual result | Result | Evidence | Severity | Recommended fix |', '|---|---|---|---|---|---|---|---|---|---|'];
for (const r of rows) {
  const actual = r.status === 'PASS' ? r.actual || 'As expected.' : `${r.actual ? r.actual + ' ; ' : ''}${r.err}`;
  const evidence = r.status === 'FAIL' && r.shots.length ? `screenshot (see audit-evidence) ; ${r.durationMs} ms` : `${r.durationMs} ms`;
  lines.push(`| ${r.id} | ${r.module} | ${cell(r.scenario)}${r.unclear ? ' **(requirement unclear)**' : ''} | ${cell(r.steps)} | ${cell(r.expected)} | ${cell(actual).slice(0, 700)} | **${r.status}** | ${cell(evidence)} | ${r.severity} | ${cell(r.fix ?? (r.status === 'PASS' ? '-' : 'see defect list'))} |`);
}
writeFileSync(output, lines.join('\n') + '\n');
const count = (s) => rows.filter((r) => r.status === s).length;
const summary = { total: rows.length, pass: count('PASS'), fail: count('FAIL'), blocked: count('BLOCKED'), notRun: 0, failed: rows.filter((r) => r.status === 'FAIL').map((r) => `${r.id} (${r.severity})`) };
summary.passPct = rows.length ? Math.round((summary.pass / rows.length) * 1000) / 10 : 0;
if (summaryOut) writeFileSync(summaryOut, JSON.stringify(summary, null, 2));
console.log(JSON.stringify(summary));
