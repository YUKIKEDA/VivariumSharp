import type { SidebarsConfig } from "@docusaurus/plugin-content-docs";

const sidebars: SidebarsConfig = {
  docsSidebar: [
    "index",
    {
      type: "category",
      label: "チュートリアル",
      collapsed: false,
      items: [
        "tutorials/getting-started",
        "tutorials/transactions-and-tensors",
        "tutorials/wpf-desktop-plugin",
      ],
    },
    {
      type: "category",
      label: "ハウツーガイド",
      collapsed: false,
      items: [
        "how-to/marshal-ui-thread",
        "how-to/zero-copy-tensors",
        "how-to/transactions-and-rollback",
        "how-to/errors-progress-cancellation",
        "how-to/supervise-and-stream-scripts",
        "how-to/attach-vscode-jupyter",
        "how-to/bundle-portable-python",
        "how-to/publish-nativeaot",
      ],
    },
    {
      type: "category",
      label: "リファレンス",
      collapsed: false,
      items: [
        "reference/csharp-attributes-and-contracts",
        "reference/csharp-host-and-context",
        "reference/csharp-shared-memory",
        "reference/csharp-python-and-bundler",
        "reference/csharp-errors",
        "reference/python-guest-sdk",
        "reference/type-mapping-and-wire-protocol",
      ],
    },
    {
      type: "category",
      label: "解説",
      collapsed: false,
      items: [
        "explanation/out-of-process-architecture",
        "explanation/zero-reflection-source-generator",
        "explanation/concurrency-and-shared-memory",
      ],
    },
  ],
};

export default sidebars;
