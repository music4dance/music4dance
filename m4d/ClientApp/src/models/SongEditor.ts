import { DanceRatingDelta, DanceRatingVote, VoteDirection } from "./DanceRatingDelta";
import { serializeArtists } from "./ArtistNames";
import type { AxiosInstance } from "axios";
import { Song } from "./Song";
import type { SongFilter } from "./SongFilter";
import { SongHistory } from "./SongHistory";
import { PropertyType, type PropertyValue, SongProperty } from "./SongProperty";
import { TrackModel } from "./TrackModel";
import { safeDanceDatabase } from "@/helpers/DanceEnvironmentManager";
import { formatNow } from "@/helpers/timeHelpers";
import { Tag } from "./Tag";

export class SongEditor {
  public songId: string;
  private properties: SongProperty[];
  private initialCount: number;
  public user?: string;
  public modified: boolean;
  public admin: boolean; // Requires put rather than patch
  public axios?: AxiosInstance;
  // These are initializers to mollify linting, shouldn't be necessary
  public initialSong: Song = new Song();
  private initialHistory: SongHistory = new SongHistory();
  // The unsaved dance vote that followed from the like state (see setLike)
  private likeVote?: { vote: DanceRatingVote; properties: SongProperty[] };
  // Dances the user has voted on directly since the last save
  private directVotes: string[] = [];

  public constructor(axios?: AxiosInstance, user?: string, history?: SongHistory) {
    history = history ? history : new SongHistory();
    this.songId = history.id;
    this.properties = [...history.properties];
    this.initialCount = history.properties.length;
    this.user = user;
    this.modified = false;
    this.admin = false;
    this.setInitials(history, user);
    this.axios = axios;
  }

  public clone(): SongEditor {
    return new SongEditor(this.axios, this.user, this.history);
  }

  private setInitials(history: SongHistory, user?: string): void {
    this.initialSong = Song.fromHistory(history, user);
    this.initialHistory = new SongHistory({
      id: history.id,
      properties: [...history.properties],
    });
    this.initialCount = history.properties.length;
    this.likeVote = undefined;
    this.directVotes = [];
  }

  public get history(): SongHistory {
    return new SongHistory({ id: this.songId, properties: this.properties });
  }

  public get song(): Song {
    return Song.fromHistory(this.history, this.user);
  }

  public get userHasPreviousChanges(): boolean {
    if (!this.user) {
      throw new Error("Attempted to edit a song without a user");
    }
    return this.initialSong.wasModifiedBy(this.user);
  }

  public get editHistory(): SongHistory {
    const history = this.history;
    const init = this.initialCount;
    return new SongHistory({
      id: history.id,
      properties: history.properties.slice(init, history.properties.length),
    });
  }

  public get songHistory(): SongHistory {
    const history = this.history;
    return new SongHistory({
      id: history.id,
      properties: history.properties.slice(0, history.properties.length),
    });
  }

  public getExternalChanges(other: SongEditor): SongHistory {
    // Verify that we're asking to save changes from a clone
    if (this.modified) {
      throw new Error("Attempting to add changes to an active editor");
    }
    if (this.initialCount !== other.initialCount) {
      throw new Error("Attempting to save from an unrelated editor");
    }

    return other.editHistory;
  }

  public async saveExternalChanges(other: SongEditor): Promise<void> {
    this.getExternalChanges(other).properties.forEach((p) => this.history.properties.push(p));

    return await this.saveChanges();
  }

  public async appendHistory(history: SongHistory): Promise<void> {
    this.properties.push(...history.properties);
    await this.saveChanges();
  }

  public async saveChanges(): Promise<void> {
    if (!this.axios) {
      throw new Error("No axios instance available to save changes");
    }
    try {
      const admin = this.admin;
      const history = admin ? this.history : this.editHistory;
      const url = `/api/song/${history.id}`;
      if (admin) {
        await this.axios.put(url, history);
      } else {
        await this.axios.patch(url, history);
      }
      this.commit();
    } catch (e) {
      console.log(e);
      throw e;
    }
  }

  public async create(): Promise<void> {
    if (!this.axios) {
      throw new Error("No axios instance available to save changes");
    }
    try {
      await this.axios.post("/api/song/", this.songHistory);
      this.commit();
    } catch (e) {
      console.log(e);
      throw e;
    }
  }

  public commit(): void {
    this.setInitials(this.history, this.user);
    this.modified = false;
    this.admin = false;
  }

  public revert(): void {
    this.properties = [...this.initialHistory.properties];
    this.likeVote = undefined;
    this.directVotes = [];
    this.modified = false;
    this.admin = false;
  }

  public get likeState(): boolean | undefined {
    const modifiedRecord = this.song.getUserModified(this.user);
    return modifiedRecord ? modifiedRecord.like : undefined;
  }

  /**
   * Rotate through favorite -> blocked -> neither. See setLike for the filter parameter.
   */
  public toggleLike(filter?: SongFilter): void {
    this.setLike(this.rotateLike(this.likeState), filter);
  }

  /**
   * Set whether the song is in the user's favorites (true), blocked list (false) or neither.
   * When the filter that led to the song is for a single dance, the like also counts as a vote on
   * that dance: up for a favorite, down for a block. Changing the like again before saving replaces
   * that vote. A vote that the user made directly is left alone, whether it is part of this edit or
   * was saved without a matching like.
   */
  public setLike(value?: boolean | null, filter?: SongFilter): void {
    let like = "null";
    switch (value) {
      case true:
        like = "true";
        break;
      case false:
        like = "false";
        break;
    }
    this.addProperty(PropertyType.likeTag, like);
    this.voteFromLike(value, filter);
  }

  private rotateLike(like?: boolean): boolean | undefined {
    switch (like) {
      case true:
        return false;
      case false:
        return undefined;
      default:
        return true;
    }
  }

  private voteFromLike(like?: boolean | null, filter?: SongFilter): void {
    const danceId = filter?.singleDance ? filter.danceQuery.danceList[0] : undefined;
    if (!danceId || this.directVotes.includes(danceId)) {
      return;
    }

    // Take back the vote from an earlier unsaved like, so that we start from the user's own vote
    this.takeBackLikeVote();

    const song = this.song;
    if (typeof like !== "boolean" || !song.findDanceRatingById(danceId)) {
      return;
    }

    // A saved vote only follows the like if it agreed with the saved like: otherwise it was deliberate
    const vote = song.danceVote(danceId);
    const savedLike = this.initialSong.getUserModified(this.user)?.like;
    if (vote === like || (vote !== undefined && vote !== savedLike)) {
      return;
    }

    // Don't interrupt with a choice of families: only tag one if there is no doubt about it
    const families = safeDanceDatabase().getStyleFamilies(danceId);
    const family = families.length === 1 ? families[0] : filter?.familyTag;
    const likeVote = new DanceRatingVote(
      danceId,
      like ? VoteDirection.Up : VoteDirection.Down,
      family ? [family] : undefined,
    );
    const start = this.properties.length;
    this.applyVote(likeVote);
    this.likeVote = { vote: likeVote, properties: this.properties.slice(start) };
  }

  private takeBackLikeVote(): void {
    const properties = this.likeVote?.properties ?? [];
    this.properties = this.properties.filter((p) => !properties.includes(p));
    this.likeVote = undefined;
  }

  /**
   * Vote on a dance directly. Repeating a direct vote cancels it, but repeating the vote that came
   * from a like confirms it, so that it picks up any families that the user chose.
   */
  public danceVote(vote: DanceRatingVote): void {
    const { danceId, direction } = vote;
    if (this.likeVote?.vote.danceId === danceId) {
      if (this.likeVote.vote.direction === direction) {
        this.takeBackLikeVote();
      }
      this.likeVote = undefined;
    }
    this.applyVote(vote);

    // A vote that was made and then cancelled in the same edit doesn't count as a choice
    const cancelled =
      this.song.danceVote(danceId) === undefined &&
      this.initialSong.danceVote(danceId) === undefined;
    this.directVotes = this.directVotes
      .filter((id) => id !== danceId)
      .concat(cancelled ? [] : [danceId]);
  }

  private applyVote(vote: DanceRatingVote): void {
    switch (vote.direction) {
      case VoteDirection.Up:
        this.upVote(vote.danceId, vote.familyTags);
        break;
      case VoteDirection.Down:
        this.downVote(vote.danceId, vote.familyTags);
        break;
    }
  }

  private upVote(danceId: string, familyTags?: string[]): void {
    const vote = this.song.danceVote(danceId);
    let weight = 1;
    let positive: boolean | undefined = true;
    let negative: boolean | undefined;
    if (vote === true) {
      positive = false;
      weight = -1;
    } else if (vote === false) {
      negative = false;
      weight = 2;
    }
    this.setRatingProperty(danceId, weight);
    this.setVoteProperties(danceId, positive, negative, familyTags);
  }

  private downVote(danceId: string, familyTags?: string[]): void {
    const vote = this.song.danceVote(danceId);
    let weight = -1;
    let negative: boolean | undefined = true;
    let positive: boolean | undefined;
    if (vote === true) {
      positive = false;
      weight = -2;
    } else if (vote === false) {
      negative = false;
      weight = 1;
    }

    this.setRatingProperty(danceId, weight);
    this.setVoteProperties(danceId, positive, negative, familyTags);
  }

  private setRatingProperty(danceId: string, weight: number): void {
    this.addProperty(
      PropertyType.danceRatingField,
      new DanceRatingDelta(danceId, weight).toString(),
    );
  }

  private setVoteProperties(
    danceId: string,
    positive?: boolean,
    negative?: boolean,
    familyTags?: string[],
  ): void {
    const dance = safeDanceDatabase().fromId(danceId)!;
    const posTag = Tag.fromParts(dance.name, "Dance");
    const negTag = Tag.fromParts("!" + dance.name, "Dance");

    if (positive === true) {
      this.addPropertyFromObject(SongProperty.fromAddedTag(posTag.key));
    } else if (positive === false) {
      this.addPropertyFromObject(SongProperty.fromRemovedTag(posTag.key));
    }
    if (negative === true) {
      this.addPropertyFromObject(SongProperty.fromAddedTag(negTag.key));
    } else if (negative === false) {
      this.addPropertyFromObject(SongProperty.fromRemovedTag(negTag.key));
    }

    // Add family tags if provided and we're voting positive
    if (familyTags && familyTags.length > 0 && positive === true) {
      this.addPropertyFromObject(SongProperty.fromDanceFamilyTags(danceId, familyTags));
    }
  }

  public addAlbumFromTrack(track: TrackModel): void {
    const album = this.song.findAlbum(track.album!, track.trackNumber);
    const index = album ? album.index! : this.song.nextAlbumIndex;
    if (!album) {
      this.addAlbumProperty(PropertyType.albumField, track.album, index);
      if (track) {
        this.addAlbumProperty(PropertyType.trackField, track.trackNumber, index);
      }
    }
    const service = (track.serviceType[0] || "").toUpperCase();
    this.addPurchaseProperty(track.trackId, index, service, "S");
    if (track.collectionId) {
      this.addPurchaseProperty(track.collectionId, index, service, "A");
    }
  }

  public addProperty(name: string, value: PropertyValue): SongProperty {
    this.modified = true;
    this.setupEdit();
    return this.createProperty(name, value);
  }

  /**
   * Add a property from a SongProperty object
   * This is useful when using SongProperty factory methods
   */
  private addPropertyFromObject(property: SongProperty): SongProperty {
    return this.addProperty(property.name, property.value);
  }

  public addAlbumProperty(name: string, value: PropertyValue, index = 0): SongProperty {
    return this.addProperty(`${name}:${index ?? 0}`, value);
  }

  public addPurchaseProperty(
    value: PropertyValue,
    index: number,
    service: string,
    type: string,
  ): SongProperty {
    return this.addProperty(
      `${PropertyType.purchaseField}:${index ?? 0}:${service.toUpperCase()}${type.toUpperCase()}`,
      value,
    );
  }

  public modifyProperty(name: string, value?: PropertyValue): SongProperty {
    this.modified = true;
    this.setupEdit();
    let property = this.findModified(name);
    if (!property) {
      property = this.createProperty(name, value);
    } else {
      property.value = value ? value.toString() : "";
    }
    if (name === PropertyType.artistField || name === PropertyType.artistsField) {
      this.keepArtistsAfterCredit();
    }
    return property;
  }

  /**
   * Set the song's individual artists. An empty list (or undefined) hands the list back to the
   * automatic splitter; see architecture/songs/individual-artists.md §2.
   */
  public setArtists(artists?: string[]): SongProperty {
    return this.modifyProperty(PropertyType.artistsField, serializeArtists(artists ?? []));
  }

  /**
   * Replay clears Artists whenever the Artist credit changes, so within one edit an Artists
   * property must always follow any Artist property or it would be discarded.
   */
  private keepArtistsAfterCredit(): void {
    const start = this.initialCount;
    const edits = this.properties.slice(start);
    const artistsIndex = edits.findIndex((p) => p.baseName === PropertyType.artistsField);
    const artistIndex = edits.findIndex((p) => p.baseName === PropertyType.artistField);
    if (artistsIndex !== -1 && artistIndex > artistsIndex) {
      const [artists] = this.properties.splice(start + artistsIndex, 1);
      this.properties.push(artists!);
    }
  }

  /**
   * Set or clear a per-dance tempo override.
   * Produces a `Tempo+:DANCEID=value` property in the edit block.
   * Pass undefined or empty string to clear the override (reverts to song-level tempo).
   */
  public setDanceTempo(danceId: string, value: string | undefined): SongProperty {
    return this.modifyProperty(`${PropertyType.tempoField}:${danceId}`, value ?? "");
  }

  public setupEdit(user?: string): void {
    user ??= this.user;
    const properties = this.properties;
    if (properties.length > this.initialCount || (user && this.isUserMerge(user))) {
      return;
    }

    this.createProperty(
      properties.length > 0 ? PropertyType.editCommand : PropertyType.createCommand,
    );

    this.createProperty(PropertyType.userField, user ?? this.user);

    this.createProperty(PropertyType.timeField, formatNow());
  }

  private isUserMerge(user: string): boolean {
    if (this.initialCount === this.history.properties.length) {
      return false;
    }
    const idx = this.properties.findIndex((p) => p.isAction);
    if (idx === -1) {
      return false;
    }
    const props = this.properties;
    const merge = props[idx];
    if (!merge || merge.baseName !== PropertyType.mergeCommand) {
      return false;
    }
    for (let i = idx + 1; i < props.length; i++) {
      const prop = props[i];
      if (prop && prop.baseName === PropertyType.userField && prop.value === user) {
        return true;
      }
    }
    return false;
  }

  public deleteProperty(index: number): void {
    const history = this.setupHistory(index);
    let count = 1;
    if (history[index]?.isAction) {
      while (index + count < history.length && !history[index + count]?.isAction) {
        count += 1;
      }
    }

    history.splice(index, count);
  }

  public promoteProperty(index: number): void {
    const prop = this.history.properties[index];
    if (prop) {
      this.addProperty(prop.name, prop.value);
    }
  }

  public movePropertyUp(index: number): void {
    this.moveProperty(index, (index) => index - this.getPreviousSegmentSize(index));
  }

  public movePropertyDown(index: number): void {
    this.moveProperty(index, (index, size) => index + this.getSegmentSize(index + size));
  }

  public movePropertyFirst(index: number): void {
    this.moveProperty(index, (index, size) => (size === 1 ? this.getSegmentStart(index) + 1 : 0));
  }

  public movePropertyLast(index: number): void {
    this.moveProperty(index, (index, size) =>
      size === 1 ? this.getSegmentEnd(index) - 1 : this.history.properties.length - size,
    );
  }

  private moveProperty(index: number, computeInsert: (index: number, size: number) => number) {
    const history = this.setupHistory(index);
    const size = this.getSegmentSize(index);
    const insertAt = computeInsert(index, size);
    const removed = history.splice(index, size);
    history.splice(insertAt, 0, ...removed);
  }

  public insertProperty(index: number, prop: string): void {
    const history = this.setupHistory(index);
    history.splice(index, 0, SongProperty.FromString(prop));
  }

  private setupHistory(index: number): SongProperty[] {
    this.checkAdmin(index);
    this.modified = true;
    return this.properties;
  }

  private getSegmentSize(index: number): number {
    const properties = this.properties;
    if (index > properties.length) {
      return 0;
    }
    if (!properties[index]?.isAction) {
      return 1;
    }
    return this.getSegmentEnd(index + 1) - index;
  }

  private getPreviousSegmentSize(index: number): number {
    const properties = this.properties;
    if (index > properties.length) {
      return 0;
    }
    if (!properties[index]?.isAction) {
      return 1;
    }
    return index - this.getSegmentStart(index - 1);
  }

  private getSegmentStart(index: number): number {
    while (index > 0 && !this.properties[index]?.isAction) {
      index -= 1;
    }
    return index;
  }

  private getSegmentEnd(index: number): number {
    const properties = this.properties;
    while (index < properties.length && !this.properties[index]?.isAction) {
      index += 1;
    }
    return index;
  }

  private checkAdmin(index: number): void {
    if (index < this.initialCount) {
      this.admin = true;
    }
  }

  public adminEdit(properties: string): void {
    this.replaceAll(SongHistory.fromString(properties, this.songId).properties);
  }

  public replaceAll(properties: SongProperty[]): void {
    this.properties = properties;
    this.admin = true;
  }

  private createProperty(name: string, value?: PropertyValue): SongProperty {
    const property = new SongProperty({
      name: name,
      value: value ? value.toString() : undefined,
    });
    this.properties.push(property);
    return property;
  }

  private findModified(name: string): SongProperty | undefined {
    return this.modifiedProperties.find((p) => p.name === name);
  }

  private get modifiedProperties(): SongProperty[] {
    return this.properties.slice(this.initialCount);
  }
}
