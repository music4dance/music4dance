import { beforeAll, describe, expect, it } from "vitest";
import { setupTestEnvironment } from "@/helpers/TestHelpers";
import { loadTestDances } from "@/helpers/LoadTestDances";
import { loadDancesFromString } from "@/helpers/DanceLoader";
import { DanceDatabase } from "../DanceDatabase/DanceDatabase";
import { DanceQueryItem } from "../DanceQueryItem";

declare global {
  interface Window {
    danceDatabase: DanceDatabase | undefined;
  }
}

setupTestEnvironment();

describe("DanceQueryItem", () => {
  beforeAll(() => {
    window.danceDatabase = loadDancesFromString(loadTestDances());
  });

  it("parses id, threshold, and tags", () => {
    const item = DanceQueryItem.fromValue("BOL+2|Fast:Tempo|Smooth:Style");
    expect(item.id).toEqual("BOL");
    expect(item.threshold).toEqual(2);
    expect(item.primary).toBeFalsy();
    expect(item.tagQuery?.hasTags).toBe(true);
  });

  // The server takes a dance id in either case, so a link that works there has to work here
  it("parses a lower-case id", () => {
    const item = DanceQueryItem.fromValue("bol+2");
    expect(item.id).toEqual("BOL");
    expect(item.threshold).toEqual(2);
    expect(item.toString()).toEqual("BOL+2");
  });

  it.each([
    ["BOL", true],
    ["bol+2|+Fast:Tempo", true],
    ["BOL*-3", true],
    ["ZZZ", false],
    ["Bolero", false],
    ["", false],
  ])("says whether %s names a dance", (value, expected) => {
    expect(DanceQueryItem.isValidValue(value)).toBe(expected);
  });

  // As the server reads it, where the number has to fit in an int
  it("caps a huge threshold", () => {
    const item = DanceQueryItem.fromValue("BOL+99999999999");
    expect(item.threshold).toEqual(2147483647);
    expect(item.tags).toBeUndefined();
    expect(DanceQueryItem.fromValue("BOL-9999999").threshold).toEqual(-9999999);
  });

  it("parses a negative threshold", () => {
    const item = DanceQueryItem.fromValue("RMB-3|Fun:Other");
    expect(item.id).toEqual("RMB");
    expect(item.threshold).toEqual(-3);
  });

  it("defaults primary to falsy when no marker is present", () => {
    const item = DanceQueryItem.fromValue("CHA+2");
    expect(item.primary).toBeFalsy();
  });

  it("parses the primary marker", () => {
    const item = DanceQueryItem.fromValue("CHA*+2|Fast:Tempo");
    expect(item.id).toEqual("CHA");
    expect(item.primary).toBe(true);
    expect(item.threshold).toEqual(2);
    expect(item.tagQuery?.hasTags).toBe(true);
  });

  it("round-trips the primary marker through toString", () => {
    const item = DanceQueryItem.fromValue("CHA*-3|Fast:Tempo");
    expect(item.toString()).toEqual("CHA*-3|Fast:Tempo");

    const reparsed = DanceQueryItem.fromValue(item.toString());
    expect(reparsed.primary).toBe(true);
    expect(reparsed.threshold).toEqual(-3);
  });

  it("places the primary marker before the threshold sign with no tags", () => {
    const item = DanceQueryItem.fromValue("CHA*");
    expect(item.toString()).toEqual("CHA*");
  });

  it("throws on an invalid format", () => {
    expect(() => DanceQueryItem.fromValue("!invalid")).toThrow();
  });

  it("parses a primary marker with an explicit group-member target", () => {
    const item = DanceQueryItem.fromValue("LTN*CHA-1");
    expect(item.id).toEqual("LTN");
    expect(item.primary).toBe(true);
    expect(item.primaryTargetId).toEqual("CHA");
    expect(item.threshold).toEqual(-1);
  });

  it("leaves primaryTargetId undefined for a plain primary marker", () => {
    const item = DanceQueryItem.fromValue("CHA*-3|Fast:Tempo");
    expect(item.primaryTargetId).toBeUndefined();
  });

  it("round-trips a primary marker with an explicit group-member target", () => {
    const item = DanceQueryItem.fromValue("LTN*CHA-1");
    expect(item.toString()).toEqual("LTN*CHA-1");

    const reparsed = DanceQueryItem.fromValue(item.toString());
    expect(reparsed.primary).toBe(true);
    expect(reparsed.primaryTargetId).toEqual("CHA");
    expect(reparsed.threshold).toEqual(-1);
  });
});
