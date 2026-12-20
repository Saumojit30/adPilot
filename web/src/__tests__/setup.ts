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
