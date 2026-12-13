import { jsonMember, jsonObject } from "typedjson";

/** Server model for /search - see m4d/ViewModels/SiteSearchModel.cs */
@jsonObject
export class SiteSearchModel {
  @jsonMember(String) public search?: string;
  /** The artist-index name the search matches exactly, if any */
  @jsonMember(String) public artist?: string;
}
