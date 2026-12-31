import type { Config } from "@docusaurus/types";
import type * as Preset from "@docusaurus/preset-classic";

const forFiles = process.env.VIVARIUM_SITE_FOR_FILES === "1";

const config: Config = {
  title: "VivariumSharp",
  tagline: "Pure C# / NativeAOT 対応のアウトオブプロセス Python プラグイン基盤",
  url: "https://yukikeda.github.io",
  baseUrl: forFiles ? "/" : "/VivariumSharp/",
  ...(forFiles ? { future: { experimental_router: "hash" as const } } : {}),
  trailingSlash: true,
  onBrokenLinks: "throw",
  onBrokenAnchors: "throw",
  markdown: {
    format: "detect",
    mermaid: true,
  },
  i18n: {
    defaultLocale: "ja",
    locales: ["ja"],
    localeConfigs: {
      ja: { label: "日本語", htmlLang: "ja" },
    },
  },
  presets: [
    [
      "classic",
      {
        docs: {
          path: "../docs",
          routeBasePath: "/",
          sidebarPath: "./sidebars.ts",
        },
        ...(forFiles ? { sitemap: false } : {}),
        blog: false,
        pages: false,
        theme: {
          customCss: "./src/css/custom.css",
        },
      } satisfies Preset.Options,
    ],
  ],
  themes: [
    "@docusaurus/theme-mermaid",
    ...(forFiles
      ? []
      : [
          [
            "@easyops-cn/docusaurus-search-local",
            {
              docsDir: "../docs",
              docsRouteBasePath: "/",
              indexBlog: false,
              indexPages: false,
              language: ["ja", "en"],
              hashed: true,
            },
          ],
        ]),
  ],
  themeConfig: {
    colorMode: { respectPrefersColorScheme: true },
    prism: {
      additionalLanguages: ["csharp", "python", "json", "powershell", "bash"],
    },
    navbar: {
      title: "VivariumSharp",
      items: [
        { type: "docSidebar", sidebarId: "docsSidebar", position: "left", label: "ドキュメント" },
        { to: "/tutorials/getting-started/", label: "チュートリアル", position: "left" },
        { to: "/reference/csharp-host-and-context/", label: "API リファレンス", position: "left" },
        { href: "https://github.com/YUKIKEDA/VivariumSharp", label: "GitHub", position: "right" },
      ],
    },
    footer: {
      style: "dark",
      copyright: `Copyright © ${new Date().getFullYear()} VivariumSharp Contributors (MIT License)`,
    },
  } satisfies Preset.ThemeConfig,
};

export default config;
