import assert from 'node:assert/strict'
import test from 'node:test'
import { buildDocumentUploadForm } from '../src/api/documentUpload.js'

test('上传文档使用 metadataJson 字段并保留原始 JSON', () => {
  const file = new File(['hello'], 'sample.txt')
  const metadataJson = JSON.stringify({ year: 2026, department: '研发' })
  const form = buildDocumentUploadForm(file, metadataJson)

  assert.deepEqual([...form.keys()], ['file', 'metadataJson'])
  assert.equal(form.get('file'), file)
  assert.equal(form.get('metadataJson'), metadataJson)
})

test('未提供元数据时只上传文件', () => {
  const file = new File(['hello'], 'sample.txt')
  const form = buildDocumentUploadForm(file)

  assert.deepEqual([...form.keys()], ['file'])
  assert.equal(form.get('file'), file)
})
