# UserVotes Index Operations

**Type:** Runbook
**Status:** Current. The field is in code; the production rollout (steps 1 to 5 below) hasn't been run.
**Last verified:** 2026-12-15
**Code:** `m4dModels/SongIndex.cs` (`BuildIndexFields`, `DocumentFromSong`, `GetCapabilitiesAsync`),
`m4dModels/IndexCapabilities.cs`, `m4dModels/UserFilter.cs` (`GetODataFilter`),
`m4d/Utilities/FeatureFlags.cs` (`UserVotesFilter`), `m4d/Controllers/DMController.cs`
(`ReadCapabilities`)

## When to use

- Rolling the `UserVotes` index field out to an index or environment that doesn't have it yet (the
  first production rollout, or a new index after a
  [breaking migration](search-index-breaking-migration.md)).
- Repairing coverage, or turning vote searches back to the in-memory path.

## The field

`UserVotes` is a filterable string collection, added in place without a `CodeVersion` bump, the
way `Artists` was. It holds one entry for each user and non-group dance with a non-zero net vote,
`{user}|{danceId}|+` or `{user}|{danceId}|-`: the user lowercased as `Users` has it, the vote
`Song.NormalizedUserDanceRating` with unconfirmed sources included. Group votes aren't indexed; a
group in a search clause expands to `search.in` over its members.

```text
+user1|d:SLS        UserVotes/any(t: t eq 'user1|SLS|+')
+user1|d:LTN        UserVotes/any(t: search.in(t, 'user1|CHA|+,user1|RMB|+,...', ','))
-user1|x:SLS        UserVotes/all(t: t ne 'user1|SLS|-')
```

It's filterable only: no suggester (a field that already exists can't join one without a
rebuild), not searchable, not facetable. Writing it doesn't depend on reading it: every upload
writes it once the live index has it (`IndexCapabilities`, read once a batch). Reading it is the
`UserVotesFilter` feature flag. With the flag off, vote clauses (`d`, `x`) take the in-memory path
in [song-search-service](../search/song-search-service.md#predicatesearch--user-filter-post-filter).

## Rollout

The steps and the trap are the ones for `Artists`, in
[artist-index-operations](artist-index-operations.md) and
[individual-artists §6](../songs/individual-artists.md#6-backfill-and-admin-operations).

1. **Add the field.** **Admin > Search Index > Add missing fields**, on the test index first,
   then production.
2. **Wait out the schema cache** (10 minutes), or restart. `Upload` replaces whole documents, so
   an instance that still thinks the field is missing would write documents without it and wipe
   any backfilled values.
3. **Backfill** by re-saving every song: **Reload All Songs**. Don't use partial merges, for the
   reasons in individual-artists §6.2.
4. **Verify coverage** on the Search Index page. Its UserVotes column shows how many documents
   carry the field and how many have a confirmed dance rating (`dance_ALL/Votes ne null`) but no
   `UserVotes`. That second number should be zero. A larger one means step 2 was skipped, so run
   step 3 again.
5. **Turn on the read switch**, feature flag `UserVotesFilter`. Vote clauses then become exact
   OData, with no in-memory pass, and anonymous visitors can run them (a search that needs the
   in-memory predicate requires sign-in).

## Rolling back

Turn `UserVotesFilter` off. Vote clauses go back to the in-memory path at once; the field can stay
in the index.

## Local data

Reloading the local index from an `index-*.txt` export taken before the backfill leaves the field
empty, so after the `reload-local-data` skill, run step 3 until the exports carry it.

## Related

- [song-filter](../search/song-filter.md#the-user-cell): the user cell and its clauses
- [song-search-service](../search/song-search-service.md): the planner and the in-memory path
- [admin-pages](../users-admin/admin-pages.md): the Search Index page
