#!/usr/bin/env node
// Turns JUnit XML test reports (xUnit v3 --report-xunit-junit, Vitest's junit reporter) into a GitHub job summary and
// inline error annotations for failed tests. No dependencies: the reports are machine-written, so a small parser does.
//
//   node scripts/ci/junit-summary.mjs --title "Backend tests" [--base <dir>] <file-or-dir>...
//
// --base resolves relative source paths in stack traces (Vitest reports paths relative to web/). Directories are
// searched recursively for *.xml. Always exits 0: the test step itself decides whether the job fails.
import { appendFileSync, existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { isAbsolute, join, relative, resolve, sep } from 'node:path';
import { pathToFileURL } from 'node:url';

const MAX_LISTED = 50;
const MAX_ANNOTATIONS = 20;

export function decodeXml(text) {
  return text.replace(/&(#x[0-9a-f]+|#\d+|lt|gt|amp|quot|apos);/gi, (_, e) => {
    if (e[0] === '#') return String.fromCodePoint(e[1] === 'x' || e[1] === 'X' ? parseInt(e.slice(2), 16) : parseInt(e.slice(1), 10));
    return { lt: '<', gt: '>', amp: '&', quot: '"', apos: "'" }[e.toLowerCase()];
  });
}

function attributes(text) {
  const attrs = {};
  for (const m of text.matchAll(/([\w:-]+)\s*=\s*(?:"([^"]*)"|'([^']*)')/g)) attrs[m[1]] = decodeXml(m[2] ?? m[3]);
  return attrs;
}

// xUnit escapes the message itself (\n, \") before XML-encoding it; real newlines mean it wasn't.
function unescapeMessage(message) {
  return message.includes('\n') ? message : message.replaceAll('\\n', '\n').replaceAll('\\"', '"');
}

/** Parses one JUnit XML document into test cases: { name, classname, time, status, message, details }. */
export function parseJUnit(xml) {
  const cases = [];
  for (const m of xml.matchAll(/<testcase\b([^>]*?)(?:\/>|>([\s\S]*?)<\/testcase>)/g)) {
    const attrs = attributes(m[1]);
    const body = m[2] ?? '';
    const test = { name: attrs.name ?? '?', classname: attrs.classname ?? '', time: Number(attrs.time) || 0, status: 'passed' };
    const failure = /<(failure|error)\b([^>]*?)(?:\/>|>([\s\S]*?)<\/\1>)/.exec(body);
    if (failure) {
      test.status = 'failed';
      test.message = unescapeMessage(attributes(failure[2]).message ?? '').trim();
      test.details = decodeXml(failure[3] ?? '').trim();
    } else if (/<skipped\b/.test(body)) {
      test.status = 'skipped';
    }
    cases.push(test);
  }
  return cases;
}

/** First source location in a failure: .NET "in /path/File.cs:line 12", or Vitest "❯ src/x.spec.ts:2:56". */
export function sourceLocation(text) {
  const dotnet = /\bin (\S+\.cs):line (\d+)/.exec(text);
  if (dotnet) return { file: dotnet[1], line: Number(dotnet[2]) };
  const js = /(?:❯|at )\s*\(?([^\s()]+\.[cm]?[jt]sx?):(\d+)(?::(\d+))?/.exec(text);
  if (js) return { file: js[1], line: Number(js[2]), col: js[3] ? Number(js[3]) : undefined };
  return null;
}

function escapeData(s) { return s.replaceAll('%', '%25').replaceAll('\r', '%0D').replaceAll('\n', '%0A'); }
function escapeProperty(s) { return escapeData(s).replaceAll(':', '%3A').replaceAll(',', '%2C'); }

/** A GitHub workflow command that annotates the failure on its source line (or the run, when no line is known). */
export function annotation(test, { base = process.cwd(), workspace = process.cwd() } = {}) {
  const props = [];
  const loc = sourceLocation(`${test.details ?? ''}\n${test.message ?? ''}`);
  if (loc) {
    const file = relative(workspace, isAbsolute(loc.file) ? loc.file : resolve(base, loc.file)).split(sep).join('/');
    if (!file.startsWith('..')) {
      props.push(`file=${escapeProperty(file)}`, `line=${loc.line}`);
      if (loc.col) props.push(`col=${loc.col}`);
    }
  }
  props.push(`title=${escapeProperty(`Failed: ${test.name}`)}`);
  return `::error ${props.join(',')}::${escapeData(test.message || 'Test failed')}`;
}

function cell(s) { return s.replaceAll('\\', '\\\\').replaceAll('|', '\\|').replace(/\r?\n/g, ' '); }

/** Markdown summary: totals, then the failed tests with their messages. */
export function summarize(title, cases, fileCount) {
  const count = (s) => cases.filter((c) => c.status === s).length;
  const failed = cases.filter((c) => c.status === 'failed');
  const seconds = cases.reduce((t, c) => t + c.time, 0);
  const lines = [`### ${failed.length ? '❌' : '✅'} ${title}`, ''];
  if (!fileCount) return [...lines, 'No test reports were found.', ''].join('\n');
  lines.push(`**${count('passed')}** passed, **${failed.length}** failed, **${count('skipped')}** skipped ` +
    `(${cases.length} tests in ${fileCount} report${fileCount === 1 ? '' : 's'}, ${seconds.toFixed(1)} s)`, '');
  if (failed.length) {
    lines.push('| Failed test | Message |', '| --- | --- |');
    for (const t of failed.slice(0, MAX_LISTED)) {
      const message = (t.message || '').split('\n').slice(0, 3).join(' ');
      lines.push(`| \`${cell(t.name)}\` | ${cell(message.length > 300 ? `${message.slice(0, 300)}…` : message)} |`);
    }
    if (failed.length > MAX_LISTED) lines.push('', `…and ${failed.length - MAX_LISTED} more.`);
    lines.push('');
  }
  return lines.join('\n');
}

function reportFiles(paths) {
  const files = [];
  const walk = (p) => {
    if (!existsSync(p)) return;
    if (statSync(p).isDirectory()) for (const e of readdirSync(p).sort()) walk(join(p, e));
    else if (p.endsWith('.xml')) files.push(p);
  };
  paths.forEach(walk);
  return files;
}

function main(argv) {
  let title = 'Tests';
  let base = process.cwd();
  const paths = [];
  const args = [...argv];
  while (args.length > 0) {
    const arg = args.shift();
    if (arg === '--title') title = args.shift();
    else if (arg === '--base') base = resolve(args.shift());
    else paths.push(arg);
  }
  const files = reportFiles(paths);
  const cases = files.flatMap((f) => parseJUnit(readFileSync(f, 'utf8')));
  const workspace = process.env.GITHUB_WORKSPACE || process.cwd();
  const failed = cases.filter((c) => c.status === 'failed');
  for (const t of failed.slice(0, MAX_ANNOTATIONS)) console.log(annotation(t, { base, workspace }));
  if (!files.length) console.log(`::warning title=${escapeProperty(title)}::No JUnit reports found in ${paths.join(', ')}`);

  const markdown = summarize(title, cases, files.length);
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `${markdown}\n`);
  else console.log(markdown);
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) main(process.argv.slice(2));
