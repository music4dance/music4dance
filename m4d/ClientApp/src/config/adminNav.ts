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
        href: "/Admin/AdminSearch",
        description: "Find, modify or refresh songs by editor and date range",
      },
      {
        title: "Raw Search",
        href: "/Song/RawSearchForm",
        publicPage: true,
        description: "Query the search index directly with OData filters",
      },
      {
        title: "Shared Song Ids",
        href: "/SharedIds",
        description: "Review songs that share a music service id",
      },
      {
        title: "Tags",
        href: "/Tag/List",
        description: "Edit, merge and clean up tags",
      },
      {
        title: "Index Tag Facets",
        href: "/Admin/Tags",
        description: "Tag counts from the search index",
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
        title: "Initialization and Cleanup",
        href: "/Admin/InitializationTasks",
        description: "Site operations, search index maintenance and catalog batch jobs",
      },
      {
        title: "Uploads and Backups",
        href: "/Admin/UploadBackup",
        description: "Back up and restore the database and index; upload catalogs",
      },
    ],
  },
  {
    key: "diagnostics",
    title: "Diagnostics",
    items: [
      {
        title: "Diagnostics",
        href: "/Admin/Diagnostics",
        description:
          "Environment, memory, logging, feature flags, traffic, security and 4xx errors",
      },
      {
        title: "Ranked Search",
        href: "/Admin/RankedSearch",
        description: "The ranked-list cache behind custom search pages",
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
