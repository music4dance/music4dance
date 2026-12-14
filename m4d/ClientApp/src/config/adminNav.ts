// The one list of admin pages. The Admin dropdown in MainMenu.vue and the admin index
// (/Admin, src/pages/admin-index) both render it, so add an admin page here and nowhere else.
//
// The section keys and titles are mirrored in m4d/ViewModels/AdminSection.cs for the Razor
// breadcrumbs; AdminNavigationTests (m4d.Tests) fails if the two drift apart, or if a
// parameterless siteAdmin page action is in neither this file nor its "not a page" list.
//
// See architecture/plans/admin-section-reorganization.md.

import type { BreadCrumbItem } from "@/models/BreadCrumbItem";
import { homeCrumb } from "@/models/BreadCrumbItem";

export interface AdminNavItem {
  title: string;
  href: string;
  description?: string; // shown on the index, not in the menu
  // A page non-admins use too (song search, search history, your own Partner API keys). The
  // menu doesn't open this section just because you're on one, so ordinary browsing doesn't
  // override the section you last opened.
  publicPage?: boolean;
}

export interface AdminNavSection {
  key: string;
  title: string;
  items: AdminNavItem[];
}

export const adminIndexHref = "/Admin";

export const adminNav: AdminNavSection[] = [
  {
    key: "users",
    title: "Users & Activity",
    items: [
      {
        title: "Users",
        href: "/ApplicationUsers",
        description: "Accounts, roles, premium status and merges",
      },
      {
        title: "Activity Log",
        href: "/ActivityLog",
        description: "Sign-ups, purchases and other account events",
      },
      {
        title: "Usage Log",
        href: "/UsageLog",
        description: "Page views by user, page and day",
      },
      {
        title: "Offers",
        href: "/Offers",
        description: "Partner codes for subscribers: upload codes, see who has which",
      },
      {
        title: "Saved Searches",
        href: "/Searches?user=all&showDetails=true",
        publicPage: true,
        description: "Every user's search history",
      },
    ],
  },
  {
    key: "songs",
    title: "Songs & Tags",
    items: [
      {
        title: "All Songs",
        href: "/Song/FilterSearch?filter=Advanced----------3",
        publicPage: true,
        description: "The whole catalog, with the admin batch tools in the footer",
      },
      {
        title: "Admin Search",
        href: "/Admin/Songs/Search",
        description: "Find, modify or refresh songs by editor and date range",
      },
      {
        title: "Raw Search",
        href: "/Song/RawSearchForm",
        publicPage: true,
        description: "Query the search index directly with OData filters",
      },
      {
        title: "Song Lookup",
        href: "/Admin/Songs/Lookup",
        description: "Recently changed songs, songs by editor, songs from a list of ids",
      },
      {
        title: "Shared Song Ids",
        href: "/SharedIds",
        description: "Review songs that share a music service id",
      },
      {
        title: "Catalog Jobs",
        href: "/Admin/CatalogJobs",
        description: "Batch fixes over a whole index: individual artists, seasonal tags",
      },
      {
        title: "Upload Catalog",
        href: "/Admin/UploadCatalog",
        description: "Add songs from a file or a pasted table, with presets",
      },
      {
        title: "Export Songs to CSV",
        href: "/Admin/Songs/ExportCsv",
        description: "Download every song with a sample and a dance as CSV",
      },
      {
        title: "Tags",
        href: "/Tag/List",
        description: "Edit, merge and clean up tags; duplicates and index tag counts",
      },
    ],
  },
  {
    key: "playlists",
    title: "Playlists & Music Services",
    items: [
      {
        title: "Playlists",
        href: "/PlayList",
        description: "Music service playlists that feed the catalog",
      },
      {
        title: "Playlist Statistics",
        href: "/PlayList/Statistics",
        description: "Counts by playlist type and owner",
      },
      {
        title: "Spotify Service Account",
        href: "/Admin/SpotifyServiceAccount",
        description: "The Spotify account the site uses for playlist access",
      },
    ],
  },
  {
    key: "partner-api",
    title: "Partner API",
    items: [
      {
        title: "Clients",
        href: "/PartnerKeys/Clients",
        description: "Partner API clients, their keys and usage",
      },
      {
        title: "Unmatched Tracks",
        href: "/PartnerKeys/Unmatched",
        description: "Tracks partners looked up that aren't in the catalog",
      },
      {
        title: "My Keys",
        href: "/PartnerKeys",
        publicPage: true,
        description: "Your own Partner API keys",
      },
    ],
  },
  {
    key: "site",
    title: "Site & Data",
    items: [
      {
        title: "Site Operations",
        href: "/Admin/Operations",
        description: "Update banner, caches, fallback snapshots, test keys, the admin task",
      },
      {
        title: "Search Index",
        href: "/Admin/SearchIndex",
        description: "Each index's status; make active, clone, reset, reload, upgrade",
      },
      {
        title: "Backup & Restore",
        href: "/Admin/Backups",
        description: "Back up and restore the database and the index",
      },
    ],
  },
  {
    key: "diagnostics",
    title: "Diagnostics",
    items: [
      {
        title: "Overview",
        href: "/Admin/Diagnostics",
        description:
          "Environment, the active index, credentials, feature flags, counters, the last hour at a glance",
      },
      {
        title: "Traffic & Security",
        href: "/Admin/Traffic",
        description: "Rate limiting, crawler throttle, sign-in attempts and bot hits",
      },
      {
        title: "HTTP 4xx Errors",
        href: "/Admin/Http4xx",
        description: "The URLs that get 4xx responses, with a CSV export for triage",
      },
      {
        title: "Memory",
        href: "/Admin/Memory",
        description: "GC snapshot, force a collection, memory dumps",
      },
      {
        title: "Logging",
        href: "/Admin/Logging",
        description: "Set the log level until the next restart; emit test logs",
      },
      {
        title: "Cached Search Lists",
        href: "/Admin/RankedSearch",
        description: "The list caches behind custom search pages and vote searches",
      },
    ],
  },
];

/** The path part of an href, lower-cased, for comparing against window.location.pathname. */
export function adminNavPath(href: string): string {
  const path = href.split(/[?#]/)[0]!.toLowerCase();
  return path.length > 1 && path.endsWith("/") ? path.slice(0, -1) : path;
}

/** The section whose admin-only items include the page at `pathname`, if any. */
export function findAdminSection(pathname: string): AdminNavSection | undefined {
  const path = adminNavPath(pathname);
  return adminNav.find((s) => s.items.some((i) => !i.publicPage && adminNavPath(i.href) === path));
}

export function getAdminSection(key: string): AdminNavSection {
  const section = adminNav.find((s) => s.key === key);
  if (!section) {
    throw new Error(`Unknown admin section: ${key}`);
  }
  return section;
}

export function adminSectionHref(key: string): string {
  return `${adminIndexHref}#${key}`;
}

/** Home > Admin > Section > Page, matching BreadCrumbItem.BuildAdminTrail on the server. */
export function adminTrail(sectionKey: string, title: string): BreadCrumbItem[] {
  const section = getAdminSection(sectionKey);
  return [
    homeCrumb,
    { text: "Administration", href: adminIndexHref },
    { text: section.title, href: adminSectionHref(section.key) },
    { text: title, active: true },
  ];
}
