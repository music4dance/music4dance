import type { AxiosInstance, InternalAxiosRequestConfig } from "axios";
import axios from "axios";
import {
  currentAntiforgeryToken,
  ensureAntiforgeryToken,
  isAntiforgeryFailure,
  refreshAntiforgeryToken,
} from "@/helpers/AntiforgeryToken";
import { currentPage } from "@/helpers/LinkHelpers";
import type { EngagementConfig } from "./EngagementConfig";

/** The site owner's role: the whole admin area (DanceMusicCoreService.SiteAdminRole). */
export const SITE_ADMIN_ROLE = "siteAdmin";

interface RetriableConfig extends InternalAxiosRequestConfig {
  antiforgeryRetried?: boolean;
}

export interface MenuContextInterface {
  helpLink?: string;
  userName?: string;
  userId?: string;
  roles?: string[];
  indexId?: string;
  expiration?: Date;
  started?: Date;
  level?: string;
  hitCount?: number;
  customerReminder?: boolean;
  marketingMessage?: string;
  xsrfToken?: string;
  isLocal?: boolean;
  isTest?: boolean;
  isProduction?: boolean;
  isTestDb?: boolean;
  isProdDb?: boolean;
  searchHealthy?: boolean;
  databaseHealthy?: boolean;
  configurationHealthy?: boolean;
  useClientSideTracking?: boolean;
  googleAdsActive?: boolean;
  /** ArtistIndex feature flag: individual-artist links, artist page matching, artist index */
  artistIndex?: boolean;
  usageTracking?: {
    enabled: boolean;
    anonymousThreshold: number;
    anonymousBatchSize: number;
    authenticatedBatchSize: number;
    maxQueueSize: number;
  };
  engagementConfig?: EngagementConfig;
}

export class MenuContext implements MenuContextInterface {
  public helpLink?: string;
  public userName?: string;
  public userId?: string;
  public roles?: string[];
  public indexId?: string;
  public expiration?: Date;
  public started?: Date;
  public level?: string;
  public hitCount?: number;
  public customerReminder?: boolean;
  public marketingMessage?: string;
  public xsrfToken?: string;
  public isTestDb?: boolean;
  public isProdDb?: boolean;
  public searchHealthy?: boolean;
  public databaseHealthy?: boolean;
  public configurationHealthy?: boolean;
  public useClientSideTracking?: boolean;
  public googleAdsActive?: boolean;
  public artistIndex?: boolean;
  public usageTracking?: {
    enabled: boolean;
    anonymousThreshold: number;
    anonymousBatchSize: number;
    authenticatedBatchSize: number;
    maxQueueSize: number;
  };
  public engagementConfig?: EngagementConfig;
  private axiosInstance?: AxiosInstance;

  public constructor(init?: MenuContextInterface) {
    Object.assign(this, init);
  }

  public get isAdmin(): boolean {
    return this.hasRole(SITE_ADMIN_ROLE);
  }

  public get isPremium(): boolean {
    return !!this.roles?.find((r) => r === "premium" || r === "trial");
  }

  public get canTag(): boolean {
    return !!this.roles?.find((r) => r === "canTag");
  }

  public get canEdit(): boolean {
    return !!this.roles?.find((r) => r === "canEdit");
  }

  public get isBeta(): boolean {
    return !!this.roles?.find((r) => r === "beta");
  }

  public get isAuthenticated(): boolean {
    return !!this.userName;
  }

  public get daysToExpiration(): number | undefined {
    if (!this.expiration) {
      return undefined;
    }
    const timeDiff = this.expiration.getTime() - Date.now();
    return timeDiff / (1000 * 60 * 60 * 24);
  }

  public hasRole(role: string): boolean {
    return !!this.roles?.includes(role);
  }

  /**
   * The sign-in or register page, coming back to this one. The address is a value inside returnUrl,
   * so it has to be encoded, or a search loses everything after its first `&`.
   */
  public getAccountLink(page: string): string {
    // If already on an identity page, pass through the existing returnUrl rather than chaining
    const isIdentityPage = window.location.pathname.toLowerCase().startsWith("/identity/");
    let returnUrl = isIdentityPage
      ? (new URLSearchParams(window.location.search).get("returnUrl") ?? "/")
      : currentPage();
    // Normalize blank/whitespace returnUrl to "/" to match server-side fallback
    if (!returnUrl || !returnUrl.trim()) {
      returnUrl = "/";
    }
    // If the destination is itself an auth page, don't chain through it — use home instead
    const authPages = [
      "/identity/account/login",
      "/identity/account/register",
      "/identity/account/logout",
    ];
    if (authPages.some((p) => returnUrl.toLowerCase().startsWith(p))) {
      returnUrl = "/";
    }
    return `/identity/account/${page}?returnUrl=${encodeURIComponent(returnUrl)}`;
  }

  /**
   * axios with the antiforgery request token on every request. Anonymous pages have no token
   * in their HTML, so the first request fetches one (see AntiforgeryToken.ts). A request the
   * server rejects for its token (the browser dropped the session cookie) is sent once more
   * with a freshly fetched token, which also sets a new cookie.
   */
  public get axiosXsrf(): AxiosInstance {
    if (!this.axiosInstance) {
      const instance = axios.create();
      instance.interceptors.request.use(async (config) => {
        const token = await ensureAntiforgeryToken(this.xsrfToken).catch(() => "");
        if (token) {
          config.headers.set("RequestVerificationToken", token);
        }
        return config;
      });
      instance.interceptors.response.use(undefined, async (error) => {
        const config = error?.config as RetriableConfig | undefined;
        if (
          !config ||
          config.antiforgeryRetried ||
          !isAntiforgeryFailure(error.response?.status, error.response?.headers)
        ) {
          throw error;
        }
        config.antiforgeryRetried = true;
        // Another request may have replaced the token since this one was sent; use that one
        // rather than fetching again.
        const sent = config.headers.get("RequestVerificationToken");
        const current = currentAntiforgeryToken(this.xsrfToken);
        const token =
          current && current !== sent ? current : await refreshAntiforgeryToken().catch(() => "");
        if (!token) {
          throw error;
        }
        config.headers.set("RequestVerificationToken", token);
        return instance.request(config);
      });
      this.axiosInstance = instance;
    }
    return this.axiosInstance;
  }

  public get isLocal(): boolean {
    return window.location.hostname === "localhost";
  }
  public get isTest(): boolean {
    return window.location.hostname.endsWith(".azurewebsites.net");
  }
  public get isProduction(): boolean {
    return window.location.hostname === "www.music4dance.net";
  }
}
