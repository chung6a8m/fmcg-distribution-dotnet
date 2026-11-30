// Metadata-only observation of the existing ServerResponse calls. Never
// subscribe to upstream 'data' or read a chunk; never call write/end/flush twice.
export function deliveryMode(env = process.env, platform = process.platform) {
  return platform === 'win32' && env.GITHUB_ACTIONS === 'true'
    && env.RUNNER_ENVIRONMENT === 'github-hosted' && env.RUNNER_OS === 'Windows'
    && env.GITHUB_EVENT_NAME === 'pull_request' && env.FMCG_DEV_HTTP_PROXY === '1'
    && env.FMCG_REL755C8_WITNESS === '1' && ['inline','buffered'].includes(env.FMCG_REL755C9_MODE)
    ? env.FMCG_REL755C9_MODE : null
}

const sizeOf = args => {
  try {
    const chunk = args[0]
    if (typeof chunk === 'string') return Buffer.byteLength(chunk, typeof args[1] === 'string' ? args[1] : 'utf8')
    if (Buffer.isBuffer(chunk) || ArrayBuffer.isView(chunk)) return chunk.byteLength
  } catch { /* A count is optional; never change the original call. */ }
  return null
}

export function observeProxyDelivery(res, identity, mode, write) {
  const started = process.hrtime.bigint()
  const rows = []
  let dropped = 0, ordinal = 0, terminal = false
  const mark = (stage, operation = null, label = null, bytes = null, outcome = null) => {
    try {
      if (rows.length >= 256) { dropped++; return }
      rows.push({ stage, operation, label, bytes, outcome,
        elapsedMs: Number(process.hrtime.bigint() - started) / 1e6,
        writableLength: Number.isSafeInteger(res.writableLength) ? res.writableLength : null,
        needDrain: typeof res.writableNeedDrain === 'boolean' ? res.writableNeedDrain : null })
    } catch { dropped++ }
  }
  const begin = (label, bytes = null) => {
    const op = ++ordinal
    mark('operation-start', op, label, bytes)
    return op
  }
  const end = (op, label, outcome = 'returned') => mark('operation-end', op, label, null, outcome)
  const wrap = name => {
    const original = res[name]
    res[name] = function (...args) {
      const label = 'response-' + name
      const op = begin(label, sizeOf(args))
      try {
        const result = Reflect.apply(original, this, args)
        end(op, label, result === false ? 'backpressure' : 'returned')
        return result
      } catch (error) {
        end(op, label, 'fault')
        throw error
      }
    }
  }
  mark('request-start')
  wrap('write')
  wrap('end')
  const drain = () => mark('response-drain')
  res.on('drain', drain)
  const finish = disposition => {
    if (terminal) return
    terminal = true
    mark(disposition)
    res.removeListener('drain', drain)
    // Run after the existing finish/close handlers and original end return.
    // This callback is not an extra response write. Missing publication is a gap.
    setImmediate(() => {
      mark('snapshot-publish')
      try {
        write('REL755C9_PROXY ' + JSON.stringify({
          schema: 'REL755C9_PROXY_V1', ...identity, mode, vitePid: process.pid,
          disposition, dropped, rows
        }))
      } catch { /* Preserve the response outcome. */ }
    })
  }
  res.once('finish', () => finish('client-finish'))
  res.once('close', () => finish('client-close'))
  return { mark, begin, end }
}
