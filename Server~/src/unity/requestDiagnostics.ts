// Only generated UUID-shaped IDs and method names belong in diagnostics.
// Callers/peers may put arbitrary data (including tokens) in these fields.
export function diagnosticRequestId(id: unknown): string {
  return typeof id === 'string' &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id)
    ? id
    : '[custom id]';
}

export function diagnosticMethod(method: unknown): string {
  return typeof method === 'string' && /^[a-z][a-z0-9_]{0,63}$/.test(method) &&
    !/^[0-9a-f]{64}$/i.test(method)
    ? method
    : '[invalid method]';
}
