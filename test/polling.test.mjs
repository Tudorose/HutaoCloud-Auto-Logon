import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(fileURLToPath(new URL('..', import.meta.url)));

async function readWorker() {
  return fs.readFile(path.join(ROOT, 'AutoLogonWorker.cs'), 'utf8');
}

test('设置值未变化时短路返回，不访问凭据管理器', async () => {
  const text = await readWorker();
  const shortCircuit = text.indexOf('string.Equals(raw, lastRawPassword');
  assert.ok(shortCircuit > 0, '缺少 lastRawPassword 短路');

  // 短路必须出现在 ProtectPasswordAsync 内、任何 SecretStore 调用之前
  const methodStart = text.indexOf('private async Task<SecretChange> ProtectPasswordAsync');
  const firstSecretStoreUse = text.indexOf('SecretStore.TryDelete()', methodStart);
  assert.ok(methodStart > 0 && firstSecretStoreUse > 0, '未找到 ProtectPasswordAsync 或其 SecretStore 调用');
  assert.ok(methodStart < shortCircuit && shortCircuit < firstSecretStoreUse, '短路未位于凭据管理器访问之前');
});

test('传输重试耗尽后清除 retryPending', async () => {
  const text = await readWorker();
  const exhausted = text.indexOf('已停止自动重试');
  assert.ok(exhausted > 0, '缺少重试耗尽分支');
  const reset = text.lastIndexOf('retryPending = false', exhausted);
  assert.ok(reset > 0, '重试耗尽分支缺少 retryPending = false');
  assert.ok(exhausted - reset < 300, 'retryPending = false 不在重试耗尽分支内');
});
