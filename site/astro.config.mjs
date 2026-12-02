import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';

export default defineConfig({
  site: 'https://dev.standardbeagle.com',
  base: '/ps-bash',
  redirects: {
    '/comparison/crescendo': '/ps-bash/comparison/powershell/#powershell-crescendo',
    '/commands/system-info': '/ps-bash/commands/processes-and-jobs/',
    '/reference/how-it-works': '/ps-bash/internals/how-it-works/',
    '/reference/environment-model': '/ps-bash/internals/environment-model/',
    '/reference/host-daemon': '/ps-bash/internals/host-daemon/',
    '/reference/ls-provider-architecture': '/ps-bash/internals/ls-provider-architecture/',
  },
  integrations: [
    starlight({
      title: 'ps-bash',
      description: 'Run real bash commands and scripts on Windows, Linux and macOS. ps-bash transpiles bash to PowerShell and returns typed .NET objects with GNU-compatible text output.',
      social: [
        { icon: 'github', label: 'GitHub', href: 'https://github.com/standardbeagle/ps-bash' },
      ],
      head: [
        {
          tag: 'script',
          attrs: {
            type: 'module',
            src: 'https://static.cloudflareinsights.com/beacon.min.js',
            'data-cf-beacon': '{"token": "e77d64f1f6f24ed9b18d06d0320e7d1a"}',
          },
        },
        {
          tag: 'meta',
          attrs: { property: 'og:image', content: 'https://dev.standardbeagle.com/ps-bash/og-card.png' },
        },
        {
          tag: 'meta',
          attrs: { property: 'og:image:alt', content: 'ps-bash: bash commands that return PowerShell objects' },
        },
        {
          tag: 'meta',
          attrs: { name: 'twitter:card', content: 'summary_large_image' },
        },
      ],
      customCss: ['./src/styles/custom.css'],
      sidebar: [
        {
          label: 'Start Here',
          items: [
            { label: 'Start: PowerShell module', slug: 'getting-started' },
            { label: 'Start: bash scripts', slug: 'getting-started-shell' },
            { label: 'Install, Upgrade, Uninstall', slug: 'install' },
            { label: 'Core Concepts', slug: 'core-concepts' },
            { label: 'Pipeline Cookbook', slug: 'guides/cookbook' },
            {
              label: 'Compared with…',
              collapsed: true,
              items: [
                { label: 'Overview', slug: 'comparison' },
                { label: 'GNU bash', slug: 'comparison/bash' },
                { label: 'Native PowerShell & Crescendo', slug: 'comparison/powershell' },
                { label: 'WSL', slug: 'comparison/wsl' },
                { label: 'Git Bash', slug: 'comparison/git-bash' },
                { label: 'Cygwin', slug: 'comparison/cygwin' },
                { label: 'uutils coreutils', slug: 'comparison/uutils' },
              ],
            },
          ],
        },
        {
          label: 'Use with AI Agents',
          items: [
            { label: 'Agent Setup', slug: 'agents/setup' },
            { label: 'Running Untrusted Shell Text', slug: 'guides/policy' },
            { label: 'Named Sessions', slug: 'agents/sessions' },
          ],
        },
        {
          label: 'Interactive Shell',
          items: [
            { label: 'The Interactive Shell', slug: 'guides/interactive-shell' },
            { label: 'Shell Configuration', slug: 'guides/shell-configuration' },
            { label: 'Jump Anywhere: z & zi', slug: 'guides/directory-jumping' },
            { label: 'Interactive TUIs', slug: 'guides/interactive-tui' },
            { label: 'gtui: Git Status Pane', slug: 'guides/gtui' },
          ],
        },
        {
          label: 'Commands',
          items: [
            { label: 'Command Index (A–Z)', slug: 'reference/commands' },
            { slug: 'commands/file-listing' },
            { slug: 'commands/file-content' },
            { slug: 'commands/search' },
            { slug: 'commands/text-processing' },
            { slug: 'commands/data-processing' },
            { slug: 'commands/pipeline-tools' },
            { slug: 'commands/file-operations' },
            { slug: 'commands/output' },
            { slug: 'commands/math-sequences' },
            { slug: 'commands/encoding-hashing' },
            { slug: 'commands/compression' },
            { slug: 'commands/processes-and-jobs' },
            { slug: 'commands/system-and-environment' },
            { slug: 'commands/networking' },
            { slug: 'commands/media' },
            { slug: 'commands/git' },
          ],
        },
        {
          label: 'Reference',
          items: [
            { label: 'Shell Language', slug: 'reference/shell-language' },
            { label: 'Builtins', slug: 'reference/builtins' },
            { label: 'Environment Variables', slug: 'reference/environment-variables' },
            { label: 'ps-bash Command Line', slug: 'reference/cli' },
            { label: 'Object Types', slug: 'reference/object-types' },
            { label: 'Known Issues & Differences', slug: 'reference/known-issues' },
            { label: 'Cross-Platform', slug: 'reference/cross-platform' },
            { label: 'Upgrading from 0.14', slug: 'reference/upgrading' },
            { label: 'Glossary', slug: 'reference/glossary' },
          ],
        },
        {
          label: 'Internals',
          items: [
            { label: 'How It Works', slug: 'internals/how-it-works' },
            { label: 'The Environment Model', slug: 'internals/environment-model' },
            { label: 'The Host Daemon', slug: 'internals/host-daemon' },
            { label: 'ls Provider Architecture', slug: 'internals/ls-provider-architecture' },
          ],
        },
        {
          label: 'Extending ps-bash',
          collapsed: true,
          items: [
            { label: 'Build a CLI Wrapper', slug: 'guides/build-a-cli-wrapper' },
          ],
        },
        {
          label: 'Preview (source build only)',
          collapsed: true,
          items: [
            { label: 'Styled Output & CSS', slug: 'guides/styled-output', badge: { text: 'Source build', variant: 'caution' } },
            { label: 'Style It & Make It Interactive', slug: 'guides/build-a-styled-media-tui', badge: { text: 'Source build', variant: 'caution' } },
          ],
        },
      ],
    }),
  ],
});
