// The version rules and release notes. They only read the Git history, so they can be tested without publishing.
//
//   node release.mjs check-title                Fails unless TITLE is a valid PR title.
//   node release.mjs plan                       Prints the version to release for HEAD, or nothing.
//   node release.mjs notes <version>            Prints the release notes. Reads the released tags from stdin.
//   node release.mjs is-newest <version>        Prints true or false. Reads the released tags from stdin.
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const TYPES = ['feat', 'fix', 'perf', 'docs', 'ci', 'test', 'chore', 'refactor', 'build', 'style', 'revert'];
const TITLE = new RegExp(`^(?<type>${TYPES.join('|')})(\\((?<scope>[^()]+)\\))?(?<mark>!)?: (?<description>\\S.*)$`);
// Anywhere in the body, because squashing joins the messages of several commits. Ends at an empty line.
const BREAKING_FOOTER = /^BREAKING[ -]CHANGE: (?<text>\S.*(\n.*\S.*)*)/m;
const NOTHING = 0, PATCH = 1, MINOR = 2, MAJOR = 3;

export function isValidTitle(title) {
  return TITLE.test(title);
}

/** The version to release for the commit, or '' if it calls for none. */
export function plan(repo, commit) {
  const own = newest(versionTags(repo, '--points-at', commit));
  const isReleased = versionTags(repo, '--contains', commit).length > 0;
  const releasesNothing = levelOf(readCommits(repo, '-1', commit)[0]) === NOTHING;

  let version = '';
  if (own) {
    // An earlier run got this far, so this one finishes the same version.
    version = own;
  } else if (!isReleased && !releasesNothing) {
    const last = newest(versionTags(repo));
    version = last ? raise(last, highestLevel(readCommits(repo, `v${last}..${commit}`))) : '0.1.0';
  }
  return version;
}

/** Lists the changes since the last version that was released, which a tag alone doesn't prove. */
export function writeNotes(repo, commit, version, releasedTags) {
  const last = newest(toVersions(releasedTags).filter((released) => compare(released, version) < 0));
  const commits = readCommits(repo, last ? `v${last}..${commit}` : commit);
  const sections = [
    ['Breaking changes', (change) => change.level === MAJOR],
    ['Features', (change) => change.level === MINOR],
    ['Fixes', (change) => change.level === PATCH],
    ['Other changes', (change) => change.level === NOTHING],
  ];
  const changes = commits.map((change) => ({ ...change, level: levelOf(change) }));
  return sections
    .map(([heading, belongs]) => [heading, changes.filter(belongs)])
    .filter(([, found]) => found.length > 0)
    .map(([heading, found]) => `## ${heading}\n\n${found.map(describe).join('')}`)
    .join('\n');
}

/** Whether no higher version has been released. */
export function isNewest(version, releasedTags) {
  return toVersions(releasedTags).every((released) => compare(released, version) <= 0);
}

function levelOf({ title, body }) {
  const parts = TITLE.exec(title)?.groups;
  let level = NOTHING;
  if (parts && (parts.mark || BREAKING_FOOTER.test(body))) {
    level = MAJOR;
  } else if (parts?.type === 'feat') {
    level = MINOR;
  } else if (parts?.type === 'fix') {
    level = PATCH;
  }
  return level;
}

function highestLevel(commits) {
  return commits.map(levelOf).reduce((highest, level) => Math.max(highest, level), NOTHING);
}

function raise(version, level) {
  const [major, minor, patch] = version.split('.').map(Number);
  return {
    [MAJOR]: `${major + 1}.0.0`,
    [MINOR]: `${major}.${minor + 1}.0`,
    [PATCH]: `${major}.${minor}.${patch + 1}`,
  }[level];
}

function describe({ title, body, level }) {
  const { scope, description } = TITLE.exec(title)?.groups ?? { description: title };
  const breaking = level === MAJOR && BREAKING_FOOTER.exec(body)?.groups.text.replaceAll('\n', ' ');
  return `- ${scope ? `**${scope}:** ` : ''}${description}${breaking ? `: ${breaking}` : ''}\n`;
}

function newest(versions) {
  return versions.toSorted(compare).at(-1);
}

function compare(a, b) {
  const [left, right] = [a, b].map((version) => version.split('.').map(Number));
  return left[0] - right[0] || left[1] - right[1] || left[2] - right[2];
}

function versionTags(repo, ...filter) {
  return toVersions(git(repo, 'tag', '--list', ...filter).split('\n'));
}

function toVersions(tags) {
  return tags.filter((tag) => /^v\d+\.\d+\.\d+$/.test(tag)).map((tag) => tag.slice(1));
}

/** Newest first. */
function readCommits(repo, ...range) {
  return git(repo, 'log', '--format=%s%x1f%b%x1e', ...range)
    .split('\x1e')
    .slice(0, -1)
    .map((entry) => {
      const [title, body] = entry.replace(/^\n/, '').split('\x1f');
      return { title, body };
    });
}

function git(repo, ...args) {
  return execFileSync('git', args, { cwd: repo, encoding: 'utf8', maxBuffer: 100 * 1024 * 1024 });
}

function readTags() {
  return readFileSync(0, 'utf8').split('\n');
}

function run(command, version) {
  switch (command) {
    case 'check-title':
      if (!isValidTitle(process.env.TITLE ?? '')) {
        console.log(
          '::error::The PR title sets the version, so it must look like "feat: add dark mode", "fix(api): keep the ' +
            `last header" or "feat!: rename a setting", where ! means breaking. Types: ${TYPES.join(', ')}.`,
        );
        process.exitCode = 1;
      }
      break;
    case 'plan':
      console.log(plan('.', 'HEAD'));
      break;
    case 'notes':
      process.stdout.write(writeNotes('.', 'HEAD', version, readTags()));
      break;
    case 'is-newest':
      console.log(isNewest(version, readTags()));
      break;
    default:
      throw new Error(`Unknown command: ${command}`);
  }
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) {
  run(...process.argv.slice(2));
}
