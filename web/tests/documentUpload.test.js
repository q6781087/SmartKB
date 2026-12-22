import assert from 'node:assert/strict'
import test from 'node:test'
import { buildDocumentUploadForm } from '../src/api/documentUpload.js'

test('上传文档使用后端约定的 metadata 字段并保留原始 JSON', () => {
  const file = new File(['hello'], 'sample.txt')
  const metadata = JSON.stringify({ year: 2026, department: '研发' })
  const form = buildDocumentUploadForm(file, metadata)

  assert.deepEqual([...form.keys()], ['file', 'metadata'])
  assert.equal(form.get('file'), file)
  assert.equal(form.get('metadata'), metadata)
})

test('未提供元数据时只上传文件', () => {
  const file = new File(['hello'], 'sample.txt')
  const form = buildDocumentUploadForm(file)

  assert.deepEqual([...form.keys()], ['file'])
  assert.equal(form.get('file'), file)
})
