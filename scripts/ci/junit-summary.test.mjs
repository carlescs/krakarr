import assert from 'node:assert/strict';
import { test } from 'node:test';
import { annotation, parseJUnit, sourceLocation, summarize } from './junit-summary.mjs';

// Trimmed from real xUnit v3 (--report-xunit-junit) and Vitest junit output.
const XUNIT = `<testsuites name="Test results" tests="3" failures="1"><testsuite name="/w/tests/A.Tests.dll" tests="3">` +
  `<testcase name="A.Tests.T.Passes(x: \\&quot;y\\&quot;)" time="0.025000" classname="A.Tests.T" />` +
  `<testcase name="A.Tests.T.Skipped" time="0.000000" classname="A.Tests.T"><skipped>skip sample</skipped></testcase>` +
  `<testcase name="A.Tests.T.Fails" time="0.017000" classname="A.Tests.T"><failure message="Assert.Equal() Failure: Strings differ\\nExpected: \\&quot;a &lt;b&gt; &amp; c\\&quot;\\nActual:   \\&quot;x\\&quot;">` +
  `   at A.Tests.T.Fails() in /w/tests/A.Tests/T.cs:line 4\n   at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs()</failure></testcase>` +
  `</testsuite></testsuites>`;

const VITEST = `<?xml version="1.0" encoding="UTF-8" ?>
<testsuites name="vitest tests" tests="2" failures="1" errors="0" time="0.014">
    <testsuite name="src/app/zz.spec.ts" tests="2" failures="1" errors="0" skipped="0" time="0.014">
        <testcase classname="src/app/zz.spec.ts" name="Zz &gt; fails on purpose" time="0.0107">
            <failure message="expected &apos;a&apos; to be &apos;x&apos; // Object.is equality" type="AssertionError">
AssertionError: expected &apos;a&apos; to be &apos;x&apos; // Object.is equality

 ❯ src/app/zz.spec.ts:2:56
            </failure>
        </testcase>
        <testcase classname="src/app/zz.spec.ts" name="Zz &gt; passes" time="0.0009">
        </testcase>
    </testsuite>
</testsuites>`;

test('parses xUnit cases, statuses and escaped messages', () => {
  const cases = parseJUnit(XUNIT);
  assert.deepEqual(cases.map((c) => c.status), ['passed', 'skipped', 'failed']);
  assert.equal(cases[0].name, 'A.Tests.T.Passes(x: \\"y\\")');
  assert.equal(cases[2].message, 'Assert.Equal() Failure: Strings differ\nExpected: "a <b> & c"\nActual:   "x"');
  assert.match(cases[2].details, /T\.cs:line 4/);
});

test('parses Vitest cases', () => {
  const cases = parseJUnit(VITEST);
  assert.deepEqual(cases.map((c) => [c.name, c.status]), [['Zz > fails on purpose', 'failed'], ['Zz > passes', 'passed']]);
  assert.equal(cases[0].message, "expected 'a' to be 'x' // Object.is equality");
});

test('finds source locations', () => {
  assert.deepEqual(sourceLocation('   at X() in /w/src/A.cs:line 12\n'), { file: '/w/src/A.cs', line: 12 });
  assert.deepEqual(sourceLocation(' ❯ src/app/zz.spec.ts:2:56'), { file: 'src/app/zz.spec.ts', line: 2, col: 56 });
  assert.equal(sourceLocation('no location here'), null);
});

test('annotations point at workspace-relative files and escape their text', () => {
  const [xunitFailure] = parseJUnit(XUNIT).filter((c) => c.status === 'failed');
  assert.equal(annotation(xunitFailure, { workspace: '/w' }),
    '::error file=tests/A.Tests/T.cs,line=4,title=Failed%3A A.Tests.T.Fails::' +
    'Assert.Equal() Failure: Strings differ%0AExpected: "a <b> & c"%0AActual:   "x"');

  const [vitestFailure] = parseJUnit(VITEST);
  assert.match(annotation(vitestFailure, { base: '/w/web', workspace: '/w' }),
    /^::error file=web\/src\/app\/zz\.spec\.ts,line=2,col=56,title=Failed%3A Zz > fails on purpose::/);

  // Outside the workspace: no file, so GitHub shows it on the run instead.
  assert.match(annotation(xunitFailure, { workspace: '/elsewhere' }), /^::error title=/);
});

test('summary lists totals and failures', () => {
  const md = summarize('Backend tests', parseJUnit(XUNIT), 1);
  assert.match(md, /^### ❌ Backend tests/);
  assert.match(md, /\*\*1\*\* passed, \*\*1\*\* failed, \*\*1\*\* skipped \(3 tests in 1 report, 0\.0 s\)/);
  assert.match(md, /\| `A\.Tests\.T\.Fails` \| Assert\.Equal\(\) Failure: Strings differ Expected: "a <b> & c" Actual: {3}"x" \|/);
  assert.match(summarize('Frontend tests', parseJUnit(VITEST).slice(1), 1), /^### ✅ Frontend tests/);
  assert.match(summarize('None', [], 0), /No test reports were found/);
});
