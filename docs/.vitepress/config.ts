import { defineConfig } from 'vitepress'
import llmstxt from 'vitepress-plugin-llms'

export default defineConfig({
  title: 'Foundatio',
  description: 'Pluggable foundation blocks for building loosely coupled distributed apps',
  base: '/',
  ignoreDeadLinks: false,
  vite: {
    plugins: [
      llmstxt({
        title: 'Foundatio Documentation',
        ignoreFiles: ['node_modules/**', '.vitepress/**']
      })
    ]
  },
  head: [
    ['link', { rel: 'icon', href: 'https://raw.githubusercontent.com/FoundatioFx/Foundatio/main/media/foundatio-icon.png', type: 'image/png' }],
    ['meta', { name: 'theme-color', content: '#3c8772' }]
  ],
  themeConfig: {
    logo: {
      light: 'https://raw.githubusercontent.com/FoundatioFx/Foundatio/master/media/foundatio.svg',
      dark: 'https://raw.githubusercontent.com/FoundatioFx/Foundatio/master/media/foundatio-dark-bg.svg'
    },
    siteTitle: false,
    nav: [
      { text: 'Guide', link: '/guide/what-is-foundatio' },
      { text: 'Mediator', link: 'https://mediator.foundatio.dev' },
      { text: 'GitHub', link: 'https://github.com/FoundatioFx/Foundatio' }
    ],
    sidebar: {
      '/guide/': [
        {
          text: 'Introduction',
          items: [
            { text: 'What is Foundatio?', link: '/guide/what-is-foundatio' },
            { text: 'Getting Started', link: '/guide/getting-started' },
            { text: 'Why Choose Foundatio?', link: '/guide/why-foundatio' }
          ]
        },
        {
          text: 'Messaging & Jobs',
          items: [
            { text: 'Messaging', link: '/guide/messaging' },
            { text: 'Durable Jobs', link: '/guide/durable-jobs' },
            { text: 'Transactional Outbox', link: '/guide/outbox' },
            { text: 'Monitoring', link: '/guide/monitoring' },
            { text: 'Migrating from Queues, Message Bus and Jobs', link: '/guide/migrating-to-messaging' },
            { text: 'Building a Transport or Job Store', link: '/guide/implementing-providers' }
          ]
        },
        {
          text: 'Core Abstractions',
          items: [
            { text: 'Caching', link: '/guide/caching' },
            { text: 'Locks', link: '/guide/locks' },
            { text: 'File Storage', link: '/guide/storage' },
            { text: 'Hosted Jobs (IJob)', link: '/guide/jobs' }
          ]
        },
        {
          text: 'Legacy APIs',
          items: [
            { text: 'Queues (IQueue)', link: '/guide/queues' },
            { text: 'Message Bus (IMessageBus)', link: '/guide/message-bus' }
          ]
        },
        {
          text: 'Advanced Topics',
          items: [
            { text: 'Configuration', link: '/guide/configuration' },
            { text: 'Dependency Injection', link: '/guide/dependency-injection' },
            { text: 'Provider Behavioral Gaps', link: '/guide/provider-behavioral-gaps' },
            { text: 'Resilience', link: '/guide/resilience' },
            { text: 'Serialization', link: '/guide/serialization' }
          ]
        },
        {
          text: 'Implementations',
          items: [
            { text: 'Aliyun', link: '/guide/implementations/aliyun' },
            { text: 'AWS', link: '/guide/implementations/aws' },
            { text: 'Azure', link: '/guide/implementations/azure' },
            { text: 'Hybrid Cache', link: '/guide/implementations/hybrid-cache' },
            { text: 'In-Memory', link: '/guide/implementations/in-memory' },
            { text: 'Kafka', link: '/guide/implementations/kafka' },
            { text: 'RabbitMQ', link: '/guide/implementations/rabbitmq' },
            { text: 'Redis', link: '/guide/implementations/redis' },
            { text: 'SshNet', link: '/guide/implementations/sshnet' }
          ]
        },
        {
          text: 'Related Projects',
          items: [
            { text: 'Foundatio.CommandQuery', link: 'https://github.com/FoundatioFx/Foundatio.CommandQuery' },
            { text: 'Foundatio.Lucene', link: 'https://lucene.foundatio.dev' },
            { text: 'Foundatio.Mediator', link: 'https://mediator.foundatio.dev' },
            { text: 'Foundatio.Parsers', link: 'https://parsers.foundatio.dev' },
            { text: 'Foundatio.Repositories', link: 'https://repositories.foundatio.dev' }
          ]
        }
      ]
    },
    socialLinks: [
      { icon: 'github', link: 'https://github.com/FoundatioFx/Foundatio' },
      { icon: 'discord', link: 'https://discord.gg/6HxgFCx' }
    ],
    footer: {
      message: 'Released under the Apache 2.0 License.',
      copyright: 'Copyright © 2025 Foundatio'
    },
    editLink: {
      pattern: 'https://github.com/FoundatioFx/Foundatio/edit/main/docs/:path'
    },
    search: {
      provider: 'local'
    }
  },
  markdown: {
    lineNumbers: false,
    codeTransformers: [
      {
        name: 'snippet-transformer',
        preprocess(code, options) {
          return code
        }
      }
    ]
  }
})
