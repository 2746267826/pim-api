/// <reference types="node" />
// @vitest-environment node
import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import path from 'node:path'
import { describe, expect, it } from 'vitest'

const repositoryRoot = path.resolve(process.cwd(), '../..')

describe('first-admin setup log gate', () => {
  it('runs the synthetic positive/negative matrix and rejects the legacy classifier', () => {
    const output = execFileSync(
      'python3',
      [path.join(repositoryRoot, 'scripts/ci/setup_log_gate.py'), '--self-test'],
      { encoding: 'utf8' },
    )
    expect(output).toContain('初始化日志门禁自测通过')
  })

  it('wires one dedicated gate step into every acceptance artifact upload', () => {
    const workflow = readFileSync(
      path.join(repositoryRoot, '.github/workflows/api-acceptance.yml'),
      'utf8',
    )
    const gateSteps = workflow.match(/^\s*id: setup-log-gate\s*$/gm) ?? []
    expect(gateSteps).toHaveLength(3)
    expect(workflow.match(/scripts\/ci\/setup_log_gate\.py/g) ?? []).toHaveLength(3)
    expect(workflow).not.toContain('request_path.startswith("/api/setup")')

    const uploadBlocks = workflow.split(/^\s*- name: /m)
      .filter((block) => block.includes('uses: actions/upload-artifact@'))
    expect(uploadBlocks).toHaveLength(3)
    for (const block of uploadBlocks) {
      expect(block).toContain("steps.setup-log-gate.outputs.safe == 'true'")
      expect(block).toContain("steps.setup-log-gate.outcome == 'success'")
    }
    expect(workflow).toContain('- setup-parse-leak')
    expect(workflow).toContain('setup-parse-leak')
  })
})
