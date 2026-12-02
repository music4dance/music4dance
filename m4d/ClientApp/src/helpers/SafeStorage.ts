// Web storage that never throws. A browser that blocks site data (cookies and storage disabled,
// some locked-down profiles and embedded webviews) throws a SecurityError on any access to
// sessionStorage or localStorage, even just reading the property. Everything the site keeps there
// is a convenience (a dismissed alert, a remembered menu section, a cache), so when storage is
// unavailable reads return null and writes do nothing, rather than breaking the page.

export interface SafeStorage {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
  removeItem(key: string): void;
}

function wrap(getStorage: () => Storage): SafeStorage {
  return {
    getItem(key: string): string | null {
      try {
        return getStorage().getItem(key);
      } catch {
        return null;
      }
    },
    setItem(key: string, value: string): void {
      try {
        getStorage().setItem(key, value);
      } catch {
        // Unavailable or full: skip it
      }
    },
    removeItem(key: string): void {
      try {
        getStorage().removeItem(key);
      } catch {
        // Unavailable: nothing was stored
      }
    },
  };
}

// The globals are read inside each call, so a test's stub (or a browser that throws on the
// property itself) is seen every time.
export const safeSessionStorage: SafeStorage = wrap(() => window.sessionStorage);
export const safeLocalStorage: SafeStorage = wrap(() => window.localStorage);
