@{
    RootModule        = 'PerfApi.psm1'
    ModuleVersion     = '1.0.0'
    GUID              = 'b7e6c1a2-9f34-4c88-8a11-0f0f0f0f0f01'
    Author            = 'CRAFT perf-harness'
    Description       = 'Synthetic HTTP endpoints for load-testing CRAFT in http-only mode. Not for production.'
    PowerShellVersion = '7.2'
    FunctionsToExport = @('Invoke-PerfPing', 'Invoke-PerfEcho', 'Invoke-PerfCpu', 'Invoke-PerfSleep', 'Invoke-PerfJson', 'Invoke-PerfFile', 'Invoke-PerfBgEnqueue', 'Push-PerfBg', 'Push-PerfBgLeaf', 'Invoke-PerfManyRuns', 'Push-PerfHold', 'Invoke-PerfThreads', 'Invoke-PerfTableOp', 'Push-PerfCheck', 'Invoke-PerfCheckCounts', 'Push-PerfSeq', 'Invoke-PerfSeqResult', 'Push-PerfSeqWorker', 'Invoke-PerfSeqWorkerEnqueue', 'Invoke-PerfSeqWorkerResult', 'Invoke-PerfThreadBreakdown', 'Invoke-PerfSeedRuns', 'Invoke-ListPerf', 'Invoke-PerfWhoami', 'Invoke-PerfTimerTick', 'Invoke-PerfTimerCount', 'Invoke-PerfPublish', 'Invoke-PerfWatchRun', 'Invoke-PerfAllocation', 'Invoke-PerfRuns', 'Push-PerfE2E', 'Push-PerfE2EPost', 'Invoke-PerfE2EStart', 'Invoke-PerfE2EState', 'Invoke-PerfE2ERuns', 'Invoke-PerfE2EBridge', 'Invoke-PerfE2ELegacy', 'Invoke-PerfHang', 'Invoke-PerfBgHangEnqueue', 'Push-PerfBgHang', 'Invoke-PerfHangRelease', 'Invoke-PerfModuleInfo', 'Invoke-PerfRetentionEnqueue', 'Push-PerfRetain', 'Push-PerfRetainPost', 'Invoke-PerfSettle', 'Invoke-PerfHangHttpEnqueue', 'Push-PerfHangHttp', 'Invoke-PerfLeakEnqueue', 'Push-PerfLeak', 'Invoke-ListPerfSlow', 'Invoke-PerfCoalesceCount')
    CmdletsToExport   = @()
    VariablesToExport = @()
    AliasesToExport   = @('Get-PerfPingAlias')
}
