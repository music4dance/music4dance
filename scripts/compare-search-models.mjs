#!/usr/bin/env node
/**
 * Reads the same made-up v2 searches with the server's search models (C#) and the client's
 * (TypeScript), and lists where they differ. It needs no expected answers, so it finds what nobody
 * thought to write a case for. When it finds something, fix it and add a case to
 * m4d/ClientApp/src/models/__tests__/song-filters.json.
 *
 * Run it from anywhere in the repo when code that reads, writes or describes a search changes:
 *   node scripts/compare-search-models.mjs [--count 4000] [--seed 7] [--descriptions] [--unlocked]
 *
 *   --count         how many random searches, on top of the ones that change one thing each
 *   --seed          a different seed makes different searches; the same one repeats a run
 *   --descriptions  also compare SongFilter's descriptions, which are known to differ until Phase 2
 *                   of architecture/plans/search-builder.md describes v2 searches as v3
 *   --unlocked      build the server to local/build-out, for when the dev server is running
 *
 * Each side is a test that is skipped unless M4D_COMPARE_SEARCHES names the folder with the
 * searches: CompareWithTheClient in m4dModels.Tests/SongFilterCaseTests.cs, and "compares with the
 * server" in m4d/ClientApp/src/models/__tests__/SongFilterCases.test.ts. The searches and both
 * results are left in local/compare-searches. Exits with 1 when something differs.
 */
import { spawn } from "node:child_process";
import { mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { parseArgs } from "node:util";

const { values: options } = parseArgs({
  options: {
    count: { type: "string", default: "4000" },
    seed: { type: "string", default: "7" },
    descriptions: { type: "boolean", default: false },
    unlocked: { type: "boolean", default: false },
  },
});

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const folder = join(root, "local", "compare-searches");

// ---- Searches ----

// In the order of a v2 filter's cells. The first of each is the one a search has unless it's
// picked to be different.
const cells = {
  action: ["Index", "index", "advanced", "Advanced", "", "newmusic"],
  dances: [
    "",
    "CHA",
    "cha",
    "ALL",
    "AND,CHA,RMB",
    "and,CHA,RMB",
    "ADX,CHA,RMB",
    "OOX,CHA,RMB",
    "CHA,RMB,SLS",
    "CHA+5",
    "CHA-3",
    "CHA*,RMB",
    "LTN*CHA,WLZ",
    "ltn*cha",
    "CHA|+International:Style",
    "CHA+2|+Traditional:Other|-Slow:Tempo",
    "CHA,XXX",
  ],
  sort: [
    "",
    "Dances",
    "Dances_desc",
    "Tempo",
    "tempo",
    "TEMPO_DESC",
    "Tempo_asc",
    "Modified_desc",
    "Title",
    "Length_desc",
    "Comments",
    "comments",
    "Closest",
    "Closest_desc",
    "Edited",
    "Created",
    "Mood",
    "Beat_desc",
    "Energy",
    "Bogus",
    "Bogus_desc",
  ],
  words: ["", "moon river", "`Artist:(Pink)", "`Title:(Hello) Artist:(Adele) love", "a-b", "r & b"],
  services: ["", "IS", "S", "NIS", "SNR", "R", "is", "AIS", "NR", "Q"],
  user: ["", "me|l", "-me|h", "+me|a", "jane|d:SLS", "-jane|x", "batch-s|a", "me|t:Holiday:Other"],
  tempoMin: ["", "100", "120", "0", "100.5", "1e2", "fast"],
  tempoMax: ["", "120", "100", "0", "99.25"],
  lengthMin: ["", "60", "300", "0", "1.5"],
  lengthMax: ["", "300", "60", "0"],
  page: ["", "1", "3"],
  tags: [
    "",
    "+Rock:Music",
    "+Rock:Music|-Pop:Music",
    "Rock:Music",
    "^+Holiday:Other",
    "^-Holiday:Other",
    "+Pop:Music|+Blues:Music|+Jazz:Music",
    "-X:Other|+Y:Other",
    "+ Rock:Music ",
  ],
  level: ["", "1", "3"],
};

// The same numbers every run
function makeRandom(seed) {
  let state = (seed % 2147483646) + 1;
  return () => (state = (state * 48271) % 2147483647) / 2147483647;
}

// The searches are what's being tested, so they're put together here and not by either SongFilter
const write = (search) =>
  ["v2", ...Object.keys(cells).map((name) => (search[name] ?? cells[name][0]).replaceAll("-", "\\-"))]
    .join("-");

function makeSearches(count, seed) {
  const random = makeRandom(seed);
  const pick = (items) => items[Math.floor(random() * items.length)];
  const changeOne = Object.entries(cells).flatMap(([name, values]) =>
    values.map((value) => write({ [name]: value })),
  );
  const changeAny = Array.from({ length: count }, () =>
    write(
      Object.fromEntries(
        Object.entries(cells).map(([name, values]) => [
          name,
          random() < 0.45 ? pick(values) : values[0],
        ]),
      ),
    ),
  );
  return [...new Set([...changeOne, ...changeAny])];
}

// ---- Both sides ----

function run(name, command, directory) {
  return new Promise((resolve, reject) => {
    // One string and a shell, since yarn is a .cmd file on Windows. Nothing in it comes from outside.
    const child = spawn(command, {
      cwd: directory,
      env: { ...process.env, M4D_COMPARE_SEARCHES: folder },
      shell: true,
    });
    let output = "";
    child.stdout.on("data", (data) => (output += data));
    child.stderr.on("data", (data) => (output += data));
    child.on("error", reject);
    child.on("close", (code) =>
      code === 0 ? resolve() : reject(new Error(`The ${name} failed:\n${output}`)),
    );
  });
}

const readResults = (name) => JSON.parse(readFileSync(join(folder, `${name}.json`), "utf8"));

// ---- Differences ----

// How the two write the same search is allowed to differ, as song-filters.json explains
const canonical = (written) => {
  const parts = (written ?? "").split(/(?<!\\)-/);
  parts[2] = parts[2]?.replace(/^ADX,/, "AND,").replace(/^(OOX,|ALL$)/, "");
  parts[11] = parts[11] === "1" ? "" : parts[11];
  return parts.join("-").replace(/-+$/, "");
};

const same = (field, server, client) =>
  field === "written" ? canonical(server) === canonical(client) : server === client;

const count = Number(options.count);
const seed = Number(options.seed);
if (!Number.isInteger(count) || count < 0 || !Number.isInteger(seed) || seed < 0) {
  console.error("--count and --seed take whole numbers");
  process.exit(2);
}

const searches = makeSearches(count, seed);
rmSync(folder, { recursive: true, force: true });
mkdirSync(folder, { recursive: true });
writeFileSync(join(folder, "searches.json"), JSON.stringify(searches));

const unlocked = options.unlocked ? " -p:UnlockedBuildOutput=true" : "";
try {
  await Promise.all([
    run(
      "server",
      `dotnet test m4dModels.Tests/m4dModels.Tests.csproj --filter Name=CompareWithTheClient${unlocked}`,
      root,
    ),
    run(
      "client",
      'yarn vitest run src/models/__tests__/SongFilterCases.test.ts -t "compares with the server"',
      join(root, "m4d", "ClientApp"),
    ),
  ]);
} catch (error) {
  console.error(error.message);
  process.exit(2);
}

const [server, client] = [readResults("server"), readResults("client")];
const differences = new Map();
searches.forEach((search, i) => {
  const fields = new Set([...Object.keys(server[i]), ...Object.keys(client[i])]);
  if (!options.descriptions) {
    fields.delete("description");
  }
  [...fields]
    .filter((field) => !same(field, server[i][field], client[i][field]))
    .forEach((field) => {
      const found = { search, server: server[i][field], client: client[i][field] };
      differences.set(field, [...(differences.get(field) ?? []), found]);
    });
});

const converted = client.filter((c) => c.v3).length;
console.log(`${searches.length} searches (seed ${seed}), ${converted} of them converted to v3`);
if (differences.size === 0) {
  console.log("No differences");
}
differences.forEach((found, field) => {
  console.log(`\n${field}: ${found.length} differ`);
  // The shortest say the most about what caused them
  [...found]
    .sort((a, b) => a.search.length - b.search.length)
    .slice(0, 10)
    .forEach((d) => {
      console.log(`  ${d.search}\n    server: ${d.server}\n    client: ${d.client}`);
    });
});
process.exit(differences.size === 0 ? 0 : 1);
