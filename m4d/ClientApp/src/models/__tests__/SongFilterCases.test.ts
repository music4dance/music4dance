import { readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { beforeAll, describe, expect, it } from "vitest";
import { loadTestDances } from "@/helpers/LoadTestDances";
import { DanceQuery } from "../DanceQuery";
import { SongQueryConverter } from "../Query/SongQueryConverter";
import { SongFilter } from "../SongFilter";
import sharedCases from "./song-filters.json";

// Cases are shared with m4dModels.Tests/SongFilterCaseTests.cs, so the server and the client read
// and write a v2 search the same way. Where they don't, and it's deliberate, the case says why.
interface FilterCase {
  filter: string;
  reads: Record<string, unknown>;
  says?: string[];
  server?: Record<string, unknown>;
  differs?: string;
}

const cases = sharedCases.cases as FilterCase[];

/** Everything a filter reads as, less what's empty. Mirrors Read in SongFilterCaseTests.cs */
function read(filter: SongFilter): Record<string, unknown> {
  const dances = filter.danceQuery;
  const valid = isValid(filter);
  const sort = filter.sort;
  const values = {
    version: filter.version,
    action: filter.action,
    dances: filter.dances,
    sortOrder: filter.sortOrder,
    searchString: filter.searchString,
    purchase: filter.purchase,
    user: filter.user,
    tempoMin: filter.tempoMin,
    tempoMax: filter.tempoMax,
    lengthMin: filter.lengthMin,
    lengthMax: filter.lengthMax,
    page: filter.page,
    tags: filter.tags,
    level: filter.level,
    written: filter.query,
    raw: filter.isRaw || undefined,
    unknownDance: !valid || undefined,
    singleDance: (valid && !filter.isRaw && filter.singleDance) || undefined,
    allDances: dances.isExclusive || undefined,
    scopeDance: valid ? dances.primaryDanceId : undefined,
    sort: sort.resolvedId + (sort.direction === "desc" ? "_desc" : ""),
  };
  return Object.fromEntries(Object.entries(values).filter(([, v]) => v !== undefined && v !== ""));
}

const isValid = ({ danceQuery }: SongFilter): boolean =>
  !(danceQuery instanceof DanceQuery) || danceQuery.isValid;

function readAll(filter: SongFilter): Record<string, unknown> {
  const query =
    isValid(filter) && !filter.isRaw ? SongQueryConverter.fromFilter(filter) : undefined;
  return {
    ...read(filter),
    ...(query && {
      v3: query.toString(),
      spelling: SongQueryConverter.spelling(query),
      v3Description: query.description,
    }),
    ...(isValid(filter) && { description: filter.description }),
  };
}

describe("v2 filters shared with the server", () => {
  beforeAll(() => {
    window.danceDatabaseJson = loadTestDances();
  });

  it.each(cases)("reads '$filter'", ({ filter, reads, says }) => {
    const parsed = SongFilter.buildFilter(filter);
    expect(read(parsed)).toEqual(reads);
    says?.forEach((phrase) =>
      expect(parsed.description.toLowerCase()).toContain(phrase.toLowerCase()),
    );
  });

  it.each(cases)("writes '$filter' so that it reads the same", ({ filter }) => {
    const written = SongFilter.buildFilter(filter).query;
    expect(SongFilter.buildFilter(written).query).toEqual(written);
  });

  // One side of scripts/compare-search-models.mjs, which names the searches to read and where to put
  // the results. Skipped in every other run.
  const folder = process.env.M4D_COMPARE_SEARCHES;
  it.skipIf(!folder)("compares with the server", () => {
    const searches: string[] = JSON.parse(readFileSync(join(folder!, "searches.json"), "utf8"));
    const results = searches.map((s) => readAll(SongFilter.buildFilter(s)));
    writeFileSync(join(folder!, "client.json"), JSON.stringify(results));
  });
});
