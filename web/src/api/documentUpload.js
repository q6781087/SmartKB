export function buildDocumentUploadForm(file, metadataJson) {
  const form = new FormData()
  form.append('file', file)
  if (metadataJson) form.append('metadata', metadataJson)
  return form
}
