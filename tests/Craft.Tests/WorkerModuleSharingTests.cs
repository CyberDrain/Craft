using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Craft.Configuration;
using Craft.PowerShellHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Craft.Tests;

/// <summary>
/// Workers instantiate the app's script modules from one parse per process (<see cref="SharedScriptModules"/>).
/// Measured on CIPP's built modules: ~2 MB and ~60 ms CPU per extra worker, against ~19 MB / ~250 ms for a
/// manifest import per worker and ~12 MB for the SSFE clone this replaces.
/// </summary>
public class WorkerModuleSharingTests : IDisposable
{
    private const string ModuleName = "CraftShareTestModule";
    private const string Exported = "Get-CraftShareThing";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "craft-share-test-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<PowerShellWorker> _workers = [];

    public void Dispose()
    {
        foreach (var worker in _workers) worker.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* temp dir */ }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void WorkersShareOneParseButEachHasItsOwnModuleScope()
    {
        var shared = Load(WriteModule());
        var first = Open(shared);
        var second = Open(shared);

        Assert.Same(FunctionAst(first), FunctionAst(second));
        Assert.Equal("1", Eval(first, "Add-CraftShareCount"));
        Assert.Equal("2", Eval(first, "Add-CraftShareCount"));
        Assert.Equal("1", Eval(second, "Add-CraftShareCount"));
    }

    /// <summary>
    /// Hosted apps keep per-worker memos in module script scope and rely on both halves of this: the memo is still
    /// there on the worker's next invocation, and no other worker ever sees it. Clearing script scope between
    /// invocations would silently undo their caching; sharing it would hand one request another's state.
    /// </summary>
    [Fact]
    public void AModuleMemoOutlivesAnInvocationOnItsWorkerAndIsNeverSeenByAnother()
    {
        var shared = Load(WriteModule());
        var first = Open(shared);
        var second = Open(shared);
        var inModule = $"& (Get-Module {ModuleName}) ";

        Eval(first, inModule + "{ $script:Memo = [System.Collections.Generic.Dictionary[string, object]]::new(); $script:Memo['role'] = 'kept' }; $global:Stray = 1");

        Assert.Equal("kept", Eval(first, inModule + "{ $script:Memo['role'] }"));
        Assert.Equal("True", Eval(first, "$null -eq $global:Stray")); // the cleanup that kept the memo did run
        Assert.Equal("True", Eval(second, inModule + "{ $null -eq $script:Memo }"));
    }

    [Fact]
    public void EveryWorkerReportsTheModuleItsFunctionsCameFrom()
    {
        // CIPP's scheduler refuses any command whose $Command.Module is not on its allowlist.
        var shared = Load(WriteModule());

        foreach (var worker in new[] { Open(shared), Open(shared) })
        {
            Assert.Equal(ModuleName, Eval(worker, $"(Get-Command {Exported}).Module.ToString()"));
            Assert.Equal("thing:helper", Eval(worker, Exported));
        }
    }

    [Fact]
    public void ASharedModuleLooksLikeAManifestImport()
    {
        // Worker:ModuleInjections writes module scope with `& $module { }`; CIPP reads ModuleBase and calls by module.
        var manifest = WriteModule();
        var worker = Open(Load(manifest));

        var dir = Path.GetDirectoryName(manifest);

        Assert.Equal("ok", Eval(worker, $"& (Get-Module {ModuleName}) {{ 'ok' }}"));
        Assert.Equal(dir, Eval(worker, $"(Get-Module {ModuleName}).ModuleBase"));
        Assert.Equal(dir, Eval(worker, "Get-CraftShareBase"));
        Assert.Equal(dir, Eval(worker, "Get-CraftShareRoot"));
        Assert.Equal(ModuleName, Eval(worker, $"(Get-Command {Exported}).ModuleName"));
        Assert.Equal("True", Eval(worker, $"[bool](Get-Command -Module {ModuleName} -Name {Exported})"));
        Assert.Equal("Gets the share thing.", Eval(worker, $"(Get-Help {Exported}).Synopsis"));
        Assert.Equal(Directory.GetCurrentDirectory(), Eval(worker, "$PWD.Path"));
    }

    [Fact]
    public void FunctionsTheManifestDoesNotListStayInsideTheModule()
    {
        var worker = Open(Load(WriteModule()));

        Assert.Equal("False", Eval(worker, "[bool](Get-Command Get-CraftShareHelper -ErrorAction SilentlyContinue)"));
        Assert.Equal("thing:helper", Eval(worker, Exported));
    }

    public static TheoryData<string, string, string, string> ExportKeys()
    {
        var data = new TheoryData<string, string, string, string>();
        foreach (var functions in new[] { "", "FunctionsToExport = @('Get-Pub', 'Get-Aliased')", "FunctionsToExport = '*'", "FunctionsToExport = @()" })
            foreach (var aliases in new[] { "", "AliasesToExport = @('PubAlias')", "AliasesToExport = '*'", "AliasesToExport = @()" })
                foreach (var variables in new[] { "", "VariablesToExport = @('ModVar')", "VariablesToExport = '*'" })
                    foreach (var exportCall in new[] { "", "Export-ModuleMember -Function Get-Pub, Get-Priv -Alias PubAlias -Variable ModVar" })
                        data.Add(functions, aliases, variables, exportCall);
        return data;
    }

    [Theory]
    [MemberData(nameof(ExportKeys))]
    public void ASharedModuleExportsWhatAManifestImportExports(string functions, string aliases, string variables, string exportCall)
    {
        var dir = Path.Combine(_root, "CraftExports");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "CraftExports.psm1"), $$"""
            function Get-Pub { 'pub' }
            function Get-PubExtra { 'extra' }
            function Get-Priv { 'priv' }
            function Get-Aliased { [Alias('AttrAlias')] param() 'aliased' }
            Set-Alias PubAlias Get-Pub
            $ModVar = 'v'
            $script:OtherVar = 'o'
            {{exportCall}}
            """);
        var manifest = Path.Combine(dir, "CraftExports.psd1");
        File.WriteAllText(manifest, $$"""
            @{
                ModuleVersion = '2.3.4'
                RootModule    = 'CraftExports.psm1'
                {{functions}}
                {{aliases}}
                {{variables}}
            }
            """);

        var iss = InitialSessionState.CreateDefault();
        if (OperatingSystem.IsWindows())
            iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        iss.ImportPSModule([manifest]);
        var native = new PowerShellWorker(_workers.Count + 1, iss, NullLogger.Instance);
        _workers.Add(native);
        native.Initialize(new ScriptRepository(NullLogger<ScriptRepository>.Instance, new CraftSettings()), _root, new CraftSettings());
        var shared = Open(Load(manifest));

        const string probe = """
            $m = Get-Module CraftExports
            @(
                ($m.ExportedFunctions.Keys | Sort-Object) -join ','
                ($m.ExportedAliases.Keys | Sort-Object) -join ','
                ($m.ExportedVariables.Keys | Sort-Object) -join ','
                $m.Version
                [bool](Get-Command PubAlias -ErrorAction SilentlyContinue)
                (Get-Variable ModVar -ValueOnly -ErrorAction SilentlyContinue)
            ) -join ' | '
            """;
        Assert.Equal(Eval(native, probe), Eval(shared, probe));
    }

    [Theory]
    [InlineData("TypesToProcess = @('types.ps1xml')", "")]
    [InlineData("", ". $PSScriptRoot/extra.ps1")]
    [InlineData("", "Export-ModuleMember -Function Get-CraftShareThing")]
    [InlineData("NestedModules = @('Inner.psm1')", "")]
    public void AModuleItsFileCannotCarryIsImportedPerWorker(string manifestLine, string psm1Line)
    {
        var shared = Load(WriteModule(manifestLine, psm1Line));

        Assert.Empty(shared.Modules);
        Assert.Single(shared.NativeImports);
    }

    [Fact]
    public void DotSourcingInsideAFunctionStillShares()
    {
        var shared = Load(WriteModule(psm1Line: "function Invoke-CraftShareScript($Script) { . $Script }"));

        Assert.Single(shared.Modules);
        Assert.Empty(shared.NativeImports);
    }

    [Fact]
    public void RequiredAssembliesWrittenWithWindowsSeparatorsResolve()
    {
        var shared = Load(WriteModule(@"RequiredAssemblies = @('..\lib\Thing.dll')"));

        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "lib", "Thing.dll")), Assert.Single(shared.Assemblies));
    }

    [Fact]
    public void TheRealPoolBuildsWorkersThatKnowTheirModulesAndShareTheirParse()
    {
        // Warm a real pool against the fixture module laid out where the pool looks, and check every worker.
        var settings = new CraftSettings();
        settings.Worker.HttpPoolSize = 0;
        settings.Worker.BgPoolSize = 2;
        settings.Worker.ModuleInjections.Add(new ModuleInjection { Module = "CraftPoolFixture", Variable = "CraftPoolInjected" });

        var repo = new ScriptRepository(NullLogger<ScriptRepository>.Instance, settings);
        using var pool = new PowerShellWorkerPool(repo, NullLogger<PowerShellWorkerPool>.Instance,
            new ConfigurationBuilder().Build(), settings);

        pool.Initialize(enableHttp: false, enableBg: true);
        Assert.True(pool.WaitForBgReady(TimeSpan.FromMinutes(2)), "background pool never became ready");

        var workers = new List<PowerShellWorker>();
        try
        {
            for (int i = 0; i < settings.Worker.BgPoolSize; i++)
                workers.Add(pool.CheckoutBackground(CancellationToken.None));

            foreach (var worker in workers)
            {
                Assert.Equal("CraftPoolFixture", Eval(worker, "(Get-Command Get-CraftPoolFixtureThing).Module.ToString()"));
                Assert.Equal("True", Eval(worker, "& (Get-Module CraftPoolFixture) { $null -ne $script:CraftPoolInjected }"));
                Assert.EndsWith(Path.Combine("API", "Modules", "CraftPoolFixture"), Eval(worker, "(Get-Module CraftPoolFixture).ModuleBase"));
                // NestedModules cannot be shared, so this one comes in through the InitialSessionState.
                Assert.Equal("nested", Eval(worker, "Get-CraftPoolNestedThing"));
                Assert.EndsWith(Path.Combine("API", "Modules", "CraftPoolNested"), Eval(worker, "(Get-Module CraftPoolNested).ModuleBase"));
            }
            Assert.Same(FunctionAst(workers[0], "CraftPoolFixture", "Get-CraftPoolFixtureThing"),
                FunctionAst(workers[1], "CraftPoolFixture", "Get-CraftPoolFixtureThing"));
        }
        finally
        {
            foreach (var worker in workers)
                pool.Reclaim(worker, isHttp: false);
        }
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("TypesToProcess = @()", null)]
    [InlineData(@"TypesToProcess = @('Thing.types.ps1xml')", "declares TypesToProcess")]
    [InlineData(@"RequiredModules = @('Other')", "declares RequiredModules")]
    [InlineData(@"NestedModules = @('Other.psm1')", "declares NestedModules")]
    [InlineData("PrivateData = (Get-Date)", "manifest is not plain data")]
    public void OnlyModulesThatCanBringTypeDataKeepWorkersOnTheirOwnTypeTable(string manifestLine, string? expected)
    {
        var blocker = SharedScriptModules.TypeDataBlocker([WriteModule(manifestLine)]);

        if (expected is null) Assert.Null(blocker);
        else Assert.Contains(expected, blocker);
    }

    [Fact]
    public void WorkersShareOneTypeTableWhenNoModuleShipsTypeData()
    {
        // A recycled worker's own TypeTable stays reachable from the shared modules' call-site rule caches, so each
        // recycle leaked one; with one table there is nothing per worker to leave behind.
        var (pool, settings) = FixturePool(["CraftPoolFixture"]);
        using (pool)
        {
            var workers = Checkout(pool, settings);
            try
            {
                var tables = workers.Select(w => Eval(w, TypeTableId)).ToList();
                Assert.Equal(tables[0], tables[1]);
                Assert.Equal("refused", Eval(workers[0],
                    "try { Update-TypeData -TypeName System.String -MemberType NoteProperty -MemberName CraftProbe -Value 1 -ErrorAction Stop; 'updated' } catch { 'refused' }"));
                Assert.Equal("CraftPoolFixture", Eval(workers[1], "(Get-Command Get-CraftPoolFixtureThing).Module.ToString()"));
            }
            finally { foreach (var worker in workers) pool.Reclaim(worker, isHttp: false); }
        }
    }

    [Fact]
    public void AModuleThatMayBringTypeDataKeepsEachWorkerOnItsOwnTypeTable()
    {
        var (pool, settings) = FixturePool(["CraftPoolFixture", "CraftPoolNested"]);
        using (pool)
        {
            var workers = Checkout(pool, settings);
            try
            {
                Assert.NotEqual(Eval(workers[0], TypeTableId), Eval(workers[1], TypeTableId));
                Assert.Equal("updated", Eval(workers[0],
                    "try { Update-TypeData -TypeName System.String -MemberType NoteProperty -MemberName CraftProbe -Value 1 -ErrorAction Stop; 'updated' } catch { $_.Exception.Message }"));
                Assert.Equal("nested", Eval(workers[0], "Get-CraftPoolNestedThing"));
            }
            finally { foreach (var worker in workers) pool.Reclaim(worker, isHttp: false); }
        }
    }

    // The identity of the TypeTable the worker's runspace actually uses (its InitialSessionState still lists the type files).
    private const string TypeTableId =
        "$flags = [System.Reflection.BindingFlags]'NonPublic, Instance'; " +
        "$context = $ExecutionContext.GetType().GetField('_context', $flags).GetValue($ExecutionContext); " +
        "[System.Runtime.CompilerServices.RuntimeHelpers]::GetHashCode($context.GetType().GetProperty('TypeTable', $flags).GetValue($context))";

    private static (PowerShellWorkerPool, CraftSettings) FixturePool(List<string> modules)
    {
        var settings = new CraftSettings();
        settings.Worker.HttpPoolSize = 0;
        settings.Worker.BgPoolSize = 2;
        settings.Worker.BgModules = modules;
        var repo = new ScriptRepository(NullLogger<ScriptRepository>.Instance, settings);
        var pool = new PowerShellWorkerPool(repo, NullLogger<PowerShellWorkerPool>.Instance, new ConfigurationBuilder().Build(), settings);
        pool.Initialize(enableHttp: false, enableBg: true);
        Assert.True(pool.WaitForBgReady(TimeSpan.FromMinutes(2)), "background pool never became ready");
        return (pool, settings);
    }

    private static List<PowerShellWorker> Checkout(PowerShellWorkerPool pool, CraftSettings settings) =>
        Enumerable.Range(0, settings.Worker.BgPoolSize).Select(_ => pool.CheckoutBackground(CancellationToken.None)).ToList();

    [Theory]
    [InlineData(null, "Continue", "Continue")]
    [InlineData("Information", "SilentlyContinue", "SilentlyContinue")]
    [InlineData("Debug", "SilentlyContinue", "Continue")]
    public void PowerShellLogLevelDecidesWhichStreamsWorkersEmit(string? powerShellLogLevel, string verbose, string debug)
    {
        var settings = new CraftSettings();
        settings.Worker.HttpPoolSize = 0;
        settings.Worker.BgPoolSize = 1;
        settings.FileLogging.LogLevel = "Trace";
        settings.FileLogging.PowerShellLogLevel = powerShellLogLevel;

        var repo = new ScriptRepository(NullLogger<ScriptRepository>.Instance, settings);
        using var pool = new PowerShellWorkerPool(repo, NullLogger<PowerShellWorkerPool>.Instance,
            new ConfigurationBuilder().Build(), settings);
        pool.Initialize(enableHttp: false, enableBg: true);
        Assert.True(pool.WaitForBgReady(TimeSpan.FromMinutes(2)), "background pool never became ready");

        var worker = pool.CheckoutBackground(CancellationToken.None);
        try
        {
            Assert.Equal(verbose, Eval(worker, "$VerbosePreference.ToString()"));
            Assert.Equal(debug, Eval(worker, "$DebugPreference.ToString()"));
        }
        finally { pool.Reclaim(worker, isHttp: false); }
    }

    // ── Fixture ─────────────────────────────────────────────────────────────────────────────────

    private static SharedScriptModules Load(string manifest) =>
        SharedScriptModules.Load([manifest], new(StringComparer.OrdinalIgnoreCase), NullLogger.Instance);

    private PowerShellWorker Open(SharedScriptModules shared)
    {
        var iss = InitialSessionState.CreateDefault();
        if (OperatingSystem.IsWindows())
            iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        if (shared.NativeImports.Count > 0)
            iss.ImportPSModule([.. shared.NativeImports]);
        var worker = new PowerShellWorker(_workers.Count + 1, iss, NullLogger.Instance);
        _workers.Add(worker);
        var settings = new CraftSettings();
        worker.Initialize(new ScriptRepository(NullLogger<ScriptRepository>.Instance, settings), _root, settings, shared.Modules);
        return worker;
    }

    private static System.Management.Automation.Language.Ast FunctionAst(PowerShellWorker worker,
        string module = ModuleName, string function = Exported) =>
        worker.LoadedModules().Single(m => m.Name == module).ExportedFunctions[function].ScriptBlock.Ast;

    private static string Eval(PowerShellWorker worker, string script)
    {
        var results = worker.InvokeScriptAsync(ScriptBlock.Create(script)).GetAwaiter().GetResult();
        return results.FirstOrDefault()?.ToString() ?? string.Empty;
    }

    private string WriteModule(string manifestLine = "", string psm1Line = "")
    {
        var dir = Path.Combine(_root, ModuleName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"{ModuleName}.psm1"), $$"""
            {{psm1Line}}
            $script:Count = 0
            function Get-CraftShareHelper { 'helper' }
            function Get-CraftShareBase { $MyInvocation.MyCommand.Module.ModuleBase }
            function Get-CraftShareRoot { $PSScriptRoot }
            function {{Exported}} {
                <#
                .SYNOPSIS
                    Gets the share thing.
                #>
                "thing:$(Get-CraftShareHelper)"
            }
            function Add-CraftShareCount { $script:Count++; $script:Count }
            """);
        var manifest = Path.Combine(dir, $"{ModuleName}.psd1");
        File.WriteAllText(manifest, $$"""
            @{
                ModuleVersion     = '1.0.0'
                GUID              = '{{Guid.NewGuid()}}'
                RootModule        = '.\{{ModuleName}}.psm1'
                FunctionsToExport = @('{{Exported}}', 'Add-CraftShareCount', 'Get-CraftShareBase', 'Get-CraftShareRoot')
                {{manifestLine}}
            }
            """);
        return manifest;
    }
}
