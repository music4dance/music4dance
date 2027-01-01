import { mount } from "@vue/test-utils";
import { expect } from "vitest";
import { MenuContext } from "@/models/MenuContext";
import { createBootstrap } from "bootstrap-vue-next";
import { setupTestEnvironment } from "./TestHelpers";

declare global {
  interface Window {
    menuContext: MenuContext;
    model_: unknown;
  }
}

setupTestEnvironment();

export function loadTestPage(app: unknown, model?: unknown, menuContext?: MenuContext) {
  const bsvn = createBootstrap();

  if (model) {
    (window as unknown as Record<string, unknown>).model_ = model;
  }

  if (menuContext) {
    window.menuContext = menuContext;
  }

  document.body.innerHTML = `
    <div>
        <h1>Non Vue app</h1>
        <div id="app"></div>
    </div>`;

  return mount(app, {
    attachTo: "#app",
    props: {},
    global: {
      stubs: { MainMenu: { template: "<span>MainMenu</span>" } },
      config: {},
      plugins: [bsvn],
    },
  });
}

// TODO: What is App? Can we type it more specifically? Does it actually have a provide function?
export function testPageSnapshot(app: unknown, model?: unknown, menuContext?: MenuContext): void {
  const wrapper = loadTestPage(app, model, menuContext);
  // The copyright year in PageFrame's footer would fail every page's snapshot each January
  expect(wrapper.html().replace(/© \d{4} -/, "© YEAR -")).toMatchSnapshot();
}
