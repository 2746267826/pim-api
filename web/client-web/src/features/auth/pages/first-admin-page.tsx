import { useState } from 'react'
import { useNavigate } from 'react-router'
import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import { ApiError } from '@/api/client'
import { setupApi } from '@/api/setup'
import { Button, InlineAlert, Input, Label } from '@/components/ui'
import { notifyInfo, notifySuccess } from '@/lib/notify'
import { setupErrorMessage, useFirstAdminGate } from '../first-admin-gate'

const schema = z.object({
  token: z.string().trim().min(1, '请输入服务器启动日志中的初始化 token').max(128),
  username: z.string().trim().min(1, '请输入管理员用户名').max(50),
  password: z.string().min(8, '密码至少 8 个字符').max(100),
})

/**
 * Q01 / e377：空库首次管理员初始化。
 *
 * 只提交 token / 用户名 / 密码；token 是服务启动日志里的一次性凭据，成功即作废。
 * 成功后回到可登录入口，不自动登录，也不在页面或日志里保留 token。
 */
export function FirstAdminPage() {
  const navigate = useNavigate()
  const { markConfigured } = useFirstAdminGate()
  const [formError, setFormError] = useState<string | null>(null)

  const form = useForm<z.infer<typeof schema>>({
    resolver: zodResolver(schema),
    defaultValues: { token: '', username: '', password: '' },
  })

  return (
    <div className="grid min-h-dvh place-items-center bg-surface px-4">
      <div className="w-full max-w-[420px]">
        <div className="mb-6 flex flex-col items-center gap-2">
          <span className="size-3 rounded-full bg-primary" aria-hidden />
          <h1 className="text-xl font-semibold text-text-1">首次管理员初始化</h1>
          <p className="text-[13px] text-text-3">当前数据库还没有账号，请先创建管理员</p>
        </div>

        <div className="rounded-card border border-border bg-bg p-6 shadow-card">
          <div className="mb-4 rounded-ctl border border-border bg-surface px-3 py-2.5 text-[13px] text-text-2">
            token 只出现在服务器启动日志中，24 小时内有效；创建成功后立即作废。
          </div>

          {formError && (
            <InlineAlert tone="crit" className="mb-4">
              {formError}
            </InlineAlert>
          )}

          <form
            className="space-y-4"
            onSubmit={form.handleSubmit(async (values) => {
              setFormError(null)
              try {
                await setupApi.initialize(values)
                markConfigured()
                notifySuccess('管理员已创建', '请使用新账号登录')
                navigate('/login', { replace: true })
              } catch (error) {
                if (error instanceof ApiError && error.status === 404) {
                  // 库在提交期间被另一请求完成初始化：入口已关闭，回到登录页即可。
                  markConfigured()
                  notifyInfo('初始化已完成', '数据库已有账号，请直接登录')
                  navigate('/login', { replace: true })
                  return
                }
                setFormError(setupErrorMessage(error))
              }
            })}
          >
            <div>
              <Label htmlFor="setup-token">初始化 token</Label>
              <Input
                id="setup-token"
                autoComplete="off"
                spellCheck={false}
                maxLength={128}
                placeholder="从服务器启动日志复制 PIM_BOOTSTRAP_TOKEN"
                {...form.register('token')}
              />
              {form.formState.errors.token && (
                <p className="mt-1 text-xs text-crit">{form.formState.errors.token.message}</p>
              )}
            </div>

            <div>
              <Label htmlFor="setup-username">管理员用户名</Label>
              <Input
                id="setup-username"
                autoComplete="username"
                maxLength={50}
                {...form.register('username')}
              />
              {form.formState.errors.username && (
                <p className="mt-1 text-xs text-crit">{form.formState.errors.username.message}</p>
              )}
            </div>

            <div>
              <Label htmlFor="setup-password">管理员密码</Label>
              <Input
                id="setup-password"
                type="password"
                autoComplete="new-password"
                maxLength={100}
                {...form.register('password')}
              />
              {form.formState.errors.password && (
                <p className="mt-1 text-xs text-crit">{form.formState.errors.password.message}</p>
              )}
            </div>

            <Button
              type="submit"
              variant="primary"
              className="w-full"
              loading={form.formState.isSubmitting}
            >
              创建管理员
            </Button>
          </form>
        </div>
      </div>
    </div>
  )
}
