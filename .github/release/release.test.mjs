import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, test } from 'node:test';

import { isNewest, isValidTitle, plan, writeNotes } from './release.mjs';

let repo;

beforeEach(() => {
  repo = mkdtempSync(join(tmpdir(), 'release-'));
  git('init', '--quiet', '--initial-branch=main');
});

afterEach(() => rmSync(repo, { recursive: true }));

function git(...args) {
  // Without the settings of whoever runs this, such as signing every commit.
  const env = { ...process.env, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_SYSTEM: '/dev/null' };
  const identity = ['-c', 'user.name=Test', '-c', 'user.email=test@example.com'];
  return execFileSync('git', [...identity, ...args], { cwd: repo, env, encoding: 'utf8' }).trim();
}

/** Commits as a squashed PR would, and returns the commit. */
function merge(title, body = '') {
  git('commit', '--quiet', '--allow-empty', '-m', title, '-m', body);
  return git('rev-parse', 'HEAD');
}

/** What the workflow does for a commit, apart from publishing. Returns the version, or '' if there is none. */
function release(commit) {
  const version = plan(repo, commit);
  if (version && !git('tag', '--list', `v${version}`)) {
    git('tag', `v${version}`, commit);
  }
  return version;
}

const types = ['feat', 'fix', 'perf', 'docs', 'ci', 'test', 'chore', 'refactor', 'build', 'style', 'revert'];

for (const type of types) {
  for (const title of [`${type}: add it`, `${type}(some scope): add it`, `${type}!: add it`, `${type}(api)!: add it`]) {
    test(`"${title}" is a valid title`, () => assert.equal(isValidTitle(title), true));
  }
}

for (const title of [
  '', 'Add it', 'feature: add it', 'Feat: add it', 'feat add it', 'feat:', 'feat: ', 'feat:add it', 'feat(): add it',
  'feat!(api): add it', ' feat: add it', 'Revert "feat: add it"',
]) {
  test(`"${title}" is not a valid title`, () => assert.equal(isValidTitle(title), false));
}

for (const title of ['fix: a', 'feat: a', 'feat!: a', 'chore!: a']) {
  test(`The first release is 0.1.0 for "${title}"`, () => {
    merge('Start without a type');
    assert.equal(plan(repo, merge(title)), '0.1.0');
  });
}

for (const [from, title, expected] of [
  ['0.2.3', 'fix: a', '0.2.4'],
  ['0.2.3', 'feat: a', '0.3.0'],
  ['0.2.3', 'fix!: a', '1.0.0'],
  ['1.2.3', 'fix: a', '1.2.4'],
  ['1.2.3', 'feat(ui): a', '1.3.0'],
  ['1.2.3', 'feat(ui)!: a', '2.0.0'],
  ['0.9.9', 'fix: a', '0.9.10'],
  ...types.map((type) => ['1.2.3', `${type}!: a`, '2.0.0']),
]) {
  test(`From ${from}, "${title}" gives ${expected}`, () => {
    merge('feat: before');
    git('tag', `v${from}`);
    assert.equal(plan(repo, merge(title)), expected);
  });
}

for (const footer of ['BREAKING CHANGE: it moved', 'BREAKING-CHANGE: it moved']) {
  test(`A "${footer}" footer counts as breaking, also in the middle of a squashed commit`, () => {
    merge('feat: before');
    git('tag', 'v0.2.3');
    assert.equal(plan(repo, merge('docs: a (#2)', `* First\n\nWhy.\n\n${footer}\n\n* Second\n\nRefs #1`)), '1.0.0');
  });
}

test('Mentioning a breaking change inside a sentence does not count as a footer', () => {
  merge('feat: before');
  git('tag', 'v0.2.3');
  assert.equal(plan(repo, merge('fix: a', 'Explain the BREAKING CHANGE: footer.')), '0.2.4');
});

for (const title of [...types.filter((type) => !['feat', 'fix'].includes(type)).map((type) => `${type}: a`), 'Add it']) {
  test(`"${title}" releases nothing`, () => {
    const first = merge(title);
    assert.equal(plan(repo, first), '');
    git('tag', 'v0.2.3', merge('fix: b'));
    assert.equal(plan(repo, merge(title)), '');
  });
}

test('A title without a type releases nothing, even with a breaking footer', () => {
  assert.equal(plan(repo, merge('Add it', 'BREAKING CHANGE: it moved')), '');
});

test('The highest version counts, not the newest or the last in the alphabet, and other tags are ignored', () => {
  merge('feat: before');
  for (const tag of ['v0.10.0', 'v0.9.0', 'v5', 'v3.0.0-rc.1', 'other']) {
    git('tag', tag);
  }
  assert.equal(plan(repo, merge('fix: a')), '0.10.1');
});

test('Three PRs merged together get rising versions, one each', () => {
  const commits = [merge('fix: a'), merge('feat: b'), merge('fix: c')];
  assert.deepEqual(commits.map(release), ['0.1.0', '0.2.0', '0.2.1']);
});

test('When a later commit is released first, the earlier ones have nothing left to release', () => {
  git('tag', 'v1.0.0', merge('feat: before'));
  const [a, b, c] = [merge('feat: a'), merge('fix: b'), merge('fix: c')];
  assert.deepEqual([c, a, b].map(release), ['1.1.0', '', '']);
});

test('A release that failed before it had a version is made up for by the next one', () => {
  git('tag', 'v1.0.0', merge('feat: before'));
  merge('feat: failed');
  assert.equal(plan(repo, merge('docs: a')), '');
  assert.equal(plan(repo, merge('fix: b')), '1.1.0');
});

test('Running a release again gives the same version, also after a newer one', () => {
  git('tag', 'v1.0.0', merge('feat: before'));
  const failed = merge('fix: a');
  assert.equal(release(failed), '1.0.1');
  assert.equal(release(failed), '1.0.1');
  assert.equal(release(merge('fix: b')), '1.0.2');
  assert.equal(release(failed), '1.0.1');
});

test('The notes list every change since the last release, breaking ones first', () => {
  git('tag', 'v0.2.3', merge('feat: before'));
  merge('docs: explain it (#2)');
  merge('Change without a type');
  merge('fix(ui): mend it (#3)');
  merge('feat: add it (#4)');
  merge('feat!: move it (#5)');
  const last = merge('chore: tidy (#6)', 'Why.\n\nBREAKING CHANGE: it needs\na new setting.\n\nRefs #1');

  assert.equal(writeNotes(repo, last, '1.0.0', ['v0.2.3']), `## Breaking changes

- tidy (#6): it needs a new setting.
- move it (#5)

## Features

- add it (#4)

## Fixes

- **ui:** mend it (#3)

## Other changes

- Change without a type
- explain it (#2)
`);
});

test('The first notes list everything', () => {
  merge('Start');
  assert.equal(writeNotes(repo, merge('feat: a'), '0.1.0', []), '## Features\n\n- a\n\n## Other changes\n\n- Start\n');
});

test('The notes include a version that was tagged but never released', () => {
  git('tag', 'v0.1.0', merge('feat: before'));
  git('tag', 'v0.1.1', merge('fix: unfinished'));
  const next = merge('fix: a');
  assert.equal(writeNotes(repo, next, '0.1.2', ['v0.1.0']), '## Fixes\n\n- a\n- unfinished\n');
});

test('Finishing an older release leaves out what came later', () => {
  git('tag', 'v0.1.0', merge('feat: before'));
  const failed = merge('fix: failed');
  git('tag', 'v0.1.1', failed);
  git('tag', 'v0.1.2', merge('fix: later'));
  assert.equal(writeNotes(repo, failed, '0.1.1', ['v0.1.2', 'v0.1.0']), '## Fixes\n\n- failed\n');
});

test('Only the highest released version is the newest', () => {
  assert.equal(isNewest('0.1.0', []), true);
  assert.equal(isNewest('0.10.0', ['v0.9.0', 'v0.10.0']), true);
  assert.equal(isNewest('0.9.1', ['v0.9.0', 'v0.10.0']), false);
});
