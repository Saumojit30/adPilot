import { afterAll, afterEach, beforeAll } from 'vitest'
import { resetScenario, server } from './msw'

beforeAll(() => server.listen({ onUnhandledRequest: 'error' }))
afterEach(() => {
  server.resetHandlers()
  resetScenario()
  sessionStorage.clear()
  localStorage.clear()
})
afterAll(() => server.close())

// jsdom's AbortSignal is not an instance of Node fetch's AbortSignal,
// so passing a signal to fetch throws in tests (browsers are fine).
// Use Node's transferable controller so AbortController cancellation
// (T9 design §8) is genuinely exercised.
import { transferableAbortController } from 'node:util'

globalThis.AbortController = transferableAbortController as unknown as typeof AbortController
