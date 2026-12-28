import { Link, useSearchParams } from 'react-router'
import {
  Activity,
  Bell,
  BookOpen,
  Bot,
  CalendarCog,
  Cloud,
  Copy,
  HardDrive,
  Images,
  KeyRound,
  Plug,
  Server,
  ShieldAlert,
  ShieldCheck,
  Table,
  Trash2,
  Users,
} from 'lucide-react'
import type { LucideIcon } from 'lucide-react'
import { useAuth } from '@/features/auth/auth-context'
import { APP_VERSION, useVersionInfo } from '@/api/version'
import { Card, CardSubtitle, CardTitle, Chip, PageHeader, StatusBadge } from '@/components/ui'
import { getApiBase } from '@/lib/apiBase'
import { notifySuccess } from '@/lib/notify'

interface SettingCard {
  to: string
  title: string
  description: string
  icon: LucideIcon
  /** 仅当页面尚未实现时标记（当前仅展览馆） */
  badge?: '建设中'
  /** 该卡片对应页面的接口要求 Admin 角色（ai/admin 组 Roles="admin"），非管理员不展示 */
  adminOnly?: boolean
}

interface SettingSection {
  label: string
  cards: SettingCard[]
}

const SECTIONS: SettingSection[] = [
  {
    /*
     * 「账户」是对**全员可见**的分组（不设 adminOnly）。
     * 账号安全卡必须落在这里，不能放进管理员专属的「组织」组——
     * 否则普通用户看不到入口，Q2「用户可自行更换密码」直接失效（AC-14.1）。
     */
    label: '账户',
    cards: [
      {
        to: '/settings/account',
        title: '账号安全',
        description: '修改登录密码',
        icon: KeyRound,
      },
    ],
  },
  {
    label: '连接',
    cards: [
      {
        to: '/settings/server',
        title: '服务器',
        description: '此浏览器的 API 地址、连接测试与最近连接',
        icon: Server,
      },
      {
        to: '/settings?view=cloud-accounts',
        title: '云盘账户',
        description: '管理 OneDrive 和 Google Drive 账户',
        icon: Cloud,
      },
      {
        to: '/settings/microsoft?tab=outlook',
        title: 'Outlook 日历同步',
        description: '授权、同步操作与同步记录',
        icon: CalendarCog,
      },
    ],
  },
  {
    label: '智能与自动化',
    cards: [
      { to: '/settings/note-processing', title: '笔记处理', description: '本账号在服务器保存的自动处理偏好', icon: Bot },
      { to: '/settings/notifications', title: '通知', description: '站内通知、浏览器推送与失败重试', icon: Bell },
      { to: '/settings/ai?tab=asr', title: 'AI 与 ASR', description: 'ASR 转写、模型与调用记录', icon: Bot, adminOnly: true },
      { to: '/settings/ai/my-calls', title: '我的 AI 调用记录', description: '查看本人请求、回复与调用状态', icon: Bot },
      { to: '/settings/mcp', title: 'MCP 连接', description: '客户端、令牌与工具权限', icon: Plug },
    ],
  },
  {
    label: '数据',
    cards: [
      { to: '/files', title: '文件存储', description: '在文件页管理默认来源', icon: HardDrive },
      { to: '/settings/storage', title: '存储与缓存', description: '清理查询、缩略图、播放器与传输历史', icon: HardDrive },
      { to: '/settings/data-reliability', title: '数据可信度', description: '13 规则数据体检', icon: ShieldCheck },
      { to: '/settings/calendar-data', title: '日程数据管理', description: '事件批量管理与 ICS 导入导出', icon: CalendarCog },
      { to: '/settings/recycle-bin', title: '统一回收站', description: '浏览并恢复笔记、文件、任务和日历', icon: Trash2 },
      { to: '/settings/pc-data', title: 'PC 明细查询', description: 'PC 原始记录 14 字段明细', icon: Table },
    ],
  },
]

function SettingTile({ card }: { card: SettingCard }) {
  const Icon = card.icon
  const content = (
    <>
      <div className="flex items-center gap-2.5">
        <span className="grid size-8 shrink-0 place-items-center rounded-ctl bg-surface-2 text-text-2">
          <Icon className="size-4" strokeWidth={1.75} aria-hidden />
        </span>
        <CardTitle className="truncate">{card.title}</CardTitle>
        {card.badge && (
          <StatusBadge tone="neutral" dot={false} className="ml-auto shrink-0">{card.badge}</StatusBadge>
        )}
      </div>
      <CardSubtitle className="mt-2">{card.description}</CardSubtitle>
    </>
  )
  if (card.badge) return <Card className="p-4 opacity-90">{content}</Card>
  return (
    <Link to={card.to} className="rounded-card border border-border bg-bg p-4 shadow-card transition-colors outline-none hover:border-border-strong focus-visible:outline-2 focus-visible:outline-primary-ring">
      {content}
    </Link>
  )
}

function CloudAccountsPage() {
  return (
    <div className="max-w-[880px]">
      <PageHeader
        title="云盘账户"
        actions={
          <Link to="/settings" className="text-sm text-primary underline-offset-2 hover:underline">返回设置</Link>
        }
      />
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
        <SettingTile card={{ to: '/settings/microsoft?tab=onedrive', title: 'OneDrive', description: '绑定账户与文件同步', icon: Cloud }} />
        <SettingTile card={{ to: '/settings/google', title: 'Google Drive', description: '网盘授权与账户管理', icon: HardDrive }} />
      </div>
    </div>
  )
}

export function SettingsHubPage() {
  const [params] = useSearchParams()
  return params.get('view') === 'cloud-accounts' ? <CloudAccountsPage /> : <SettingsOverview />
}

function SettingsOverview() {
  const { user } = useAuth()
  const { data: version } = useVersionInfo()

  const sections = SECTIONS.map((section) => ({
    ...section,
    cards: section.cards.filter((card) => !card.adminOnly || user?.role === 'admin'),
  })).filter((section) => section.cards.length > 0)
  if (user?.role === 'admin') {
    sections.push({
      label: '组织',
      cards: [
        { to: '/settings/users', title: '用户管理', description: '用户与角色管理', icon: Users },
      ],
    })
  }
  sections.push({
    label: '板块入口',
    cards: [
      { to: '/exhibition', title: '展览馆', description: '图表组件陈列馆', icon: Images, badge: '建设中' },
      { to: '/status', title: '状态', description: '系统与组件状态', icon: Activity },
      { to: '/diagnostics', title: '诊断', description: '跨端错误事件、脱敏与一键导出', icon: ShieldAlert },
      { to: '/devices', title: '设备管理', description: '移动设备合并/改名/导出', icon: HardDrive },
      { to: '/app-knowledge-base', title: '应用知识库', description: '应用/域名知识与分类树', icon: BookOpen },
    ],
  })

  return (
    <div>
      <PageHeader title="设置" subtitle="系统配置与数据治理的枢纽" />

      <div className="max-w-[880px] space-y-6">
        {sections.map((section) => (
          <section key={section.label}>
            <h2 className="mb-2 text-xs font-medium text-text-3">{section.label}</h2>
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-3">
              {section.cards.map((card) => <SettingTile key={card.to} card={card} />)}
            </div>
          </section>
        ))}

        {/* 关于 */}
        <section>
          <h2 className="mb-2 text-xs font-medium text-text-3">关于</h2>
          <Card className="p-4">
            <div className="flex flex-wrap items-center gap-x-6 gap-y-2 text-[13px] text-text-2">
              <span className="tnum">
                本地版本 <b className="font-semibold text-text-1">v{APP_VERSION}</b>
              </span>
              <span className="tnum">
                API 版本 <b className="font-semibold text-text-1">{version?.version ?? '—'}</b>
              </span>
              {version?.latestVersion && version.latestVersion !== version.version && (
                <StatusBadge tone="warn" dot={false}>有可用更新 {version.latestVersion}</StatusBadge>
              )}
              <span className="mono text-xs text-text-4">{getApiBase() || '本机同源'}</span>
              <Chip
                className="ml-auto"
                onClick={() => {
                  void navigator.clipboard
                    .writeText(`PIM v${APP_VERSION} / API ${version?.version ?? 'unknown'}`)
                    .then(() => notifySuccess('版本信息已复制'))
                }}
              >
                <Copy className="size-3" aria-hidden /> 复制
              </Chip>
            </div>
            {version?.capabilities && version.capabilities.length > 0 && (
              <div className="mt-3 flex flex-wrap gap-1.5">
                {version.capabilities.map((cap) => (
                  <Chip key={cap} className="mono h-6 cursor-default px-2.5 text-xs" active>
                    {cap}
                  </Chip>
                ))}
              </div>
            )}
          </Card>
        </section>
      </div>
    </div>
  )
}
