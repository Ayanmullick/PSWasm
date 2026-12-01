// Pass the native report and both exported functions from the published package under test.
export async function compareBrowserParity(report, executePowerShellResult, createPowerShellSession) {
  if (!report.nativeVersion || !report.cases?.length ||
      typeof executePowerShellResult !== 'function' || typeof createPowerShellSession !== 'function') {
    throw new Error('A native parity report and both published runtime functions are required.')
  }

  const failures = []
  for (const { name, script, expected, parseErrorIds, termination } of report.cases) {
    try {
      if (parseErrorIds || termination) {
        const session = await createPowerShellSession()
        try {
          await session.execute(report.parseMarker.initialize)
          let errorMessage
          try { await session.execute(script) } catch (error) { errorMessage = error?.message ?? String(error) }
          const { records } = await session.executeResult(report.parseMarker.observe)
          const expectedMarker = termination?.expectedMarker ?? report.parseMarker.expected
          if (errorMessage === undefined || (termination?.message !== undefined && termination.message !== errorMessage) ||
              records.length !== 1 || records[0].stream !== 'Output' || records[0].text !== expectedMarker) {
            failures.push({ name, parseErrorIds, termination, errorMessage, marker: records })
          }
        } finally {
          await session.dispose()
        }
        continue
      }
      const { records } = await executePowerShellResult(script)
      const matches = records.length === expected.length &&
        records.every(({ stream, text }, i) => stream === expected[i].stream && text === expected[i].text)
      if (!matches) failures.push({ name, expected, actual: records })
    } catch (error) {
      failures.push({ name, expected, error: String(error) })
    }
  }
  return { nativeVersion: report.nativeVersion, total: report.cases.length, passed: report.cases.length - failures.length, failures }
}
