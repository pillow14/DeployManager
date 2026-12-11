using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using DeployManager.Application.Common.Interfaces;
using DeployManager.Domain.Entities;
using DeployManager.Domain.Enums;
using DeployManager.Domain.Interfaces;

namespace DeployManager.Infrastructure.Services;

/// <summary>
/// Despliegue a un servidor Windows/IIS remoto a través de WinRM (PowerShell Remoting).
/// Mantiene el mismo motor de reglas, respaldos, manifiesto y rollback que los demás targets:
/// se empaqueta el resultado de las reglas en un ZIP, se transfiere con <c>Copy-Item -ToSession</c>
/// y se aplica en el servidor destino, reciclando el App Pool al final.
/// </summary>
public class WinRmIisDeployTarget : IDeployTarget
{
    private static readonly TimeSpan ScriptTimeout = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ILogger<WinRmIisDeployTarget> _logger;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IStoragePathProvider _paths;

    public WinRmIisDeployTarget(
        ILogger<WinRmIisDeployTarget> logger,
        IUnitOfWork unitOfWork,
        IStoragePathProvider paths)
    {
        _logger = logger;
        _unitOfWork = unitOfWork;
        _paths = paths;
    }

    public DeployTargetType TargetType => DeployTargetType.IISRemote;

    public async Task<string> BackupAsync(DeployJob job, IReadOnlyList<BackupEntry> entries, CancellationToken cancellationToken)
    {
        var backupRoot = _paths.GetBackupsRoot(job.Id);
        Directory.CreateDirectory(backupRoot);

        if (entries.Count == 0)
            return backupRoot;

        var site = await GetSiteAsync(job.SiteId, cancellationToken);

        var pairs = entries
            .GroupBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => new BackupPair(NormalizeRemotePath(g.First().SourceFullPath), g.Key))
            .ToList();

        var localJson = Path.Combine(Path.GetTempPath(), $"dm-backup-{job.Id}.json");
        var localZip = Path.Combine(Path.GetTempPath(), $"dm-backup-{job.Id}.zip");
        TryDeleteFile(localJson);
        TryDeleteFile(localZip);

        try
        {
            await File.WriteAllTextAsync(localJson, JsonSerializer.Serialize(pairs, JsonOptions), new UTF8Encoding(false), cancellationToken);

            var body = BuildBackupBody(site, job.Id, localJson, localZip);
            await RunScriptAsync(site, body, cancellationToken);

            if (!File.Exists(localZip))
            {
                _logger.LogInformation("WinRM backup for job {JobId}: no existing files to back up.", job.Id);
                await Log(job.Id, "Info", "Respaldo remoto IIS: no había archivos existentes que respaldar.", cancellationToken);
                return backupRoot;
            }

            ZipFile.ExtractToDirectory(localZip, backupRoot, overwriteFiles: true);

            await Log(job.Id, "Info", $"Respaldo remoto IIS: {pairs.Count} archivo(s) existentes respaldados.", cancellationToken);
            _logger.LogInformation("WinRM backup completed for job {JobId}: {Count} files to {Root}", job.Id, pairs.Count, backupRoot);
            return backupRoot;
        }
        finally
        {
            TryDeleteFile(localJson);
            TryDeleteFile(localZip);
        }
    }

    public async Task DeployAsync(DeployJob job, IReadOnlyList<DeployEntry> entries, CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(job.SiteId, cancellationToken);

        if (entries.Count == 0)
        {
            await RunScriptAsync(site, BuildRecycleOnlyBody(site), cancellationToken);
            await Log(job.Id, "Info", "Sin archivos para copiar. App Pool reciclado.", cancellationToken);
            return;
        }

        var (localZip, staging) = BuildStagingZip(job.Id, entries.Select(e =>
            new StagingItem(e.ExtractedFullPath, NormalizeRemotePath(e.DestinationFullPath), e.Action)), "deploy");

        try
        {
            await Log(job.Id, "Info", $"Conectando por WinRM a {site.ServerAddress} y subiendo el paquete...", cancellationToken);

            var body = BuildDeployBody(site, job.Id, localZip);
            var output = await RunScriptAsync(site, body, cancellationToken);

            var copied = ExtractMetric(output, "DM_COPIED");
            var skipped = ExtractMetric(output, "DM_SKIPPED");

            await Log(job.Id, "Info", $"Despliegue remoto completado: {copied} archivo(s) copiados, {skipped} omitido(s). App Pool '{site.AppPoolName}' reciclado.", cancellationToken);
            _logger.LogInformation("WinRM deployed job {JobId}: {Copied} copied, {Skipped} skipped", job.Id, copied, skipped);
        }
        finally
        {
            TryDeleteDirectory(staging);
            TryDeleteFile(localZip);
        }
    }

    public async Task RollbackAsync(DeployJob job, IReadOnlyList<BackupEntry> entries, string backupRoot, CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(job.SiteId, cancellationToken);

        var staging = Path.Combine(Path.GetTempPath(), $"dm-rollback-{job.Id}");
        var localZip = Path.Combine(Path.GetTempPath(), $"dm-rollback-{job.Id}.zip");
        TryDeleteDirectory(staging);
        TryDeleteFile(localZip);

        try
        {
            var filesDir = Path.Combine(staging, "files");
            Directory.CreateDirectory(filesDir);
            var items = new List<StagingItem>();
            var index = 0;

            foreach (var entry in entries)
            {
                if (cancellationToken.IsCancellationRequested) break;

                var backupFile = Path.Combine(backupRoot, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(backupFile)) continue;

                var stagedRelative = $"files/{++index:D6}";
                File.Copy(backupFile, Path.Combine(staging, stagedRelative.Replace('/', Path.DirectorySeparatorChar)), overwrite: true);
                items.Add(new StagingItem(null, NormalizeRemotePath(entry.SourceFullPath), "copy_overwrite", stagedRelative));
            }

            if (items.Count == 0)
            {
                await RunScriptAsync(site, BuildRecycleOnlyBody(site), cancellationToken);
                return;
            }

            WriteManifest(staging, items);
            ZipFile.CreateFromDirectory(staging, localZip, CompressionLevel.Fastest, includeBaseDirectory: false);

            var body = BuildDeployBody(site, job.Id, localZip);
            var output = await RunScriptAsync(site, body, cancellationToken);
            var restored = ExtractMetric(output, "DM_COPIED");

            await Log(job.Id, "Info", $"Rollback remoto IIS completado: {restored} archivo(s) restaurados. App Pool '{site.AppPoolName}' reciclado.", cancellationToken);
            _logger.LogInformation("WinRM rollback for job {JobId}: {Count} files restored", job.Id, restored);
        }
        finally
        {
            TryDeleteDirectory(staging);
            TryDeleteFile(localZip);
        }
    }

    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ExistsAsync is only supported for local/UNC targets. Use RollbackAsync for remote targets.");

    public Task UploadAsync(string localPath, string targetPath, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("UploadAsync is only supported for local/UNC targets. Use DeployAsync for remote targets.");

    public Task DownloadAsync(string targetPath, string localPath, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("DownloadAsync is only supported for local/UNC targets.");

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("DeleteAsync is only supported for local/UNC targets. Use RollbackAsync for remote targets.");

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("CreateDirectoryAsync is only supported for local/UNC targets.");

    public Task<List<string>> ListFilesAsync(string directory, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ListFilesAsync is only supported for local/UNC targets.");

    // ---------------------------------------------------------------------
    // Staging / ZIP local
    // ---------------------------------------------------------------------

    private static (string ZipPath, string StagingPath) BuildStagingZip(Guid jobId, IEnumerable<StagingItem> items, string kind)
    {
        var staging = Path.Combine(Path.GetTempPath(), $"dm-{kind}-{jobId}");
        TryDeleteDirectory(staging);

        var filesDir = Path.Combine(staging, "files");
        Directory.CreateDirectory(filesDir);

        var manifest = new List<StagingItem>();
        var index = 0;

        foreach (var item in items)
        {
            var stagedRelative = $"files/{++index:D6}";
            var staged = Path.Combine(staging, stagedRelative.Replace('/', Path.DirectorySeparatorChar));
            File.Copy(item.LocalSource!, staged, overwrite: true);
            manifest.Add(item with { LocalSource = null, StagedRelative = stagedRelative });
        }

        WriteManifest(staging, manifest);

        var zipPath = Path.Combine(Path.GetTempPath(), $"dm-{kind}-{jobId}.zip");
        TryDeleteFile(zipPath);
        ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Fastest, includeBaseDirectory: false);

        return (zipPath, staging);
    }

    private static void WriteManifest(string staging, IReadOnlyList<StagingItem> items)
        => File.WriteAllText(
            Path.Combine(staging, "manifest.json"),
            JsonSerializer.Serialize(items, JsonOptions),
            new UTF8Encoding(false));

    private static string NormalizeRemotePath(string path)
        => path.Replace('/', '\\');

    // ---------------------------------------------------------------------
    // Scripts PowerShell
    // ---------------------------------------------------------------------

    private static string BuildBackupBody(DeploySite site, Guid jobId, string localJsonPath, string localZipPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"$localZip = '{PsQuote(localZipPath)}'");
        sb.AppendLine("$remoteJson = Invoke-Command -Session $session -ScriptBlock { param($jobId) Join-Path $env:TEMP ('dm-backup-' + $jobId + '.json') } -ArgumentList '" + jobId + "'");
        sb.AppendLine($"Copy-Item -ToSession $session -Path '{PsQuote(localJsonPath)}' -Destination $remoteJson -Force");
        sb.AppendLine("$remoteZip = Invoke-Command -Session $session -ScriptBlock {");
        sb.AppendLine("    param($jsonPath, $jobId)");
        sb.AppendLine("    $ErrorActionPreference = 'Stop'");
        sb.AppendLine("    $pairs = @(Get-Content -LiteralPath $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json)");
        sb.AppendLine("    $tmp = Join-Path $env:TEMP ('dm-backup-' + $jobId)");
        sb.AppendLine("    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }");
        sb.AppendLine("    New-Item -ItemType Directory -Path $tmp -Force | Out-Null");
        sb.AppendLine("    $copied = 0");
        sb.AppendLine("    foreach ($pair in $pairs) {");
        sb.AppendLine("        if (Test-Path -LiteralPath $pair.src -PathType Leaf) {");
        sb.AppendLine("            $dst = Join-Path $tmp $pair.backup");
        sb.AppendLine("            $dstDir = Split-Path -Parent $dst");
        sb.AppendLine("            if ($dstDir) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }");
        sb.AppendLine("            Copy-Item -LiteralPath $pair.src -Destination $dst -Force");
        sb.AppendLine("            $copied++");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    $zip = Join-Path $env:TEMP ('dm-backup-' + $jobId + '.zip')");
        sb.AppendLine("    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }");
        sb.AppendLine("    if ($copied -gt 0) {");
        sb.AppendLine("        Add-Type -AssemblyName System.IO.Compression.FileSystem");
        sb.AppendLine("        [System.IO.Compression.ZipFile]::CreateFromDirectory($tmp, $zip)");
        sb.AppendLine("    }");
        sb.AppendLine("    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    Remove-Item -LiteralPath $jsonPath -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    Write-Output ('DM_COPIED=' + $copied)");
        sb.AppendLine("    if ($copied -gt 0) { Write-Output ('DM_ZIP=' + $zip) }");
        sb.AppendLine($"}} -ArgumentList $remoteJson, '{jobId}'");
        sb.AppendLine("$zipLine = @($remoteZip) | Where-Object { $_ -like 'DM_ZIP=*' } | Select-Object -First 1");
        sb.AppendLine("if ($zipLine) {");
        sb.AppendLine("    $remotePath = ($zipLine -split '=', 2)[1]");
        sb.AppendLine("    Copy-Item -FromSession $session -Path $remotePath -Destination $localZip -Force");
        sb.AppendLine("    Invoke-Command -Session $session -ScriptBlock { param($p) if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force } } -ArgumentList $remotePath | Out-Null");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string BuildDeployBody(DeploySite site, Guid jobId, string localZipPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"$localZip = '{PsQuote(localZipPath)}'");
        sb.AppendLine("$remoteZip = Invoke-Command -Session $session -ScriptBlock { param($jobId) Join-Path $env:TEMP ('dm-deploy-' + $jobId + '.zip') } -ArgumentList '" + jobId + "'");
        sb.AppendLine("Copy-Item -ToSession $session -Path $localZip -Destination $remoteZip -Force");
        sb.AppendLine("$result = Invoke-Command -Session $session -ScriptBlock {");
        sb.AppendLine("    param($appPool, $remoteZip, $jobId)");
        sb.AppendLine("    $ErrorActionPreference = 'Stop'");
        sb.AppendLine("    $work = Join-Path $env:TEMP ('dm-deploy-' + $jobId)");
        sb.AppendLine("    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }");
        sb.AppendLine("    New-Item -ItemType Directory -Path $work -Force | Out-Null");
        sb.AppendLine("    Add-Type -AssemblyName System.IO.Compression.FileSystem");
        sb.AppendLine("    [System.IO.Compression.ZipFile]::ExtractToDirectory($remoteZip, $work)");
        sb.AppendLine("    $manifest = @(Get-Content -LiteralPath (Join-Path $work 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json)");
        sb.AppendLine("    $copied = 0");
        sb.AppendLine("    $skipped = 0");
        sb.AppendLine("    foreach ($item in $manifest) {");
        sb.AppendLine("        $src = Join-Path $work ($item.stagedRelative -replace '/', '\\')");
        sb.AppendLine("        $dst = $item.destination");
        sb.AppendLine("        if ($item.action -eq 'copy_if_not_exists' -and (Test-Path -LiteralPath $dst -PathType Leaf)) { $skipped++; continue }");
        sb.AppendLine("        $dstDir = Split-Path -Parent $dst");
        sb.AppendLine("        if ($dstDir) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }");
        sb.AppendLine("        Copy-Item -LiteralPath $src -Destination $dst -Force");
        sb.AppendLine("        $copied++");
        sb.AppendLine("    }");
        sb.AppendLine("    if ($appPool) {");
        sb.AppendLine("        & \"$env:windir\\system32\\inetsrv\\appcmd.exe\" recycle apppool \"/apppool.name:$appPool\" | Out-Null");
        sb.AppendLine("        if ($LASTEXITCODE -ne 0) { throw \"No se pudo reciclar el App Pool '$appPool' (exit $LASTEXITCODE).\" }");
        sb.AppendLine("    }");
        sb.AppendLine("    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    Remove-Item -LiteralPath $remoteZip -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    Write-Output ('DM_COPIED=' + $copied)");
        sb.AppendLine("    Write-Output ('DM_SKIPPED=' + $skipped)");
        sb.AppendLine($"}} -ArgumentList '{PsQuote(site.AppPoolName ?? string.Empty)}', $remoteZip, '{jobId}'");
        sb.AppendLine("$result");
        return sb.ToString();
    }

    private static string BuildRecycleOnlyBody(DeploySite site)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Invoke-Command -Session $session -ScriptBlock {");
        sb.AppendLine("    param($appPool)");
        sb.AppendLine("    $ErrorActionPreference = 'Stop'");
        sb.AppendLine("    & \"$env:windir\\system32\\inetsrv\\appcmd.exe\" recycle apppool \"/apppool.name:$appPool\" | Out-Null");
        sb.AppendLine("    if ($LASTEXITCODE -ne 0) { throw \"No se pudo reciclar el App Pool '$appPool' (exit $LASTEXITCODE).\" }");
        sb.AppendLine("    Write-Output 'DM_APPPOOL=recycled'");
        sb.AppendLine($"}} -ArgumentList '{PsQuote(site.AppPoolName ?? string.Empty)}'");
        return sb.ToString();
    }

    private static string BuildScript(DeploySite site, string body)
    {
        var port = site.WinRmPort ?? (site.UseSsl ? 5986 : 5985);
        var useSsl = site.UseSsl ? "$true" : "$false";

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine("$ProgressPreference = 'SilentlyContinue'");
        sb.AppendLine("$sec = ConvertTo-SecureString $env:DM_WINRM_PASSWORD -AsPlainText -Force");
        sb.AppendLine("$cred = New-Object System.Management.Automation.PSCredential($env:DM_WINRM_USER, $sec)");
        sb.AppendLine("$opt = New-PSSessionOption -OperationTimeout 900000 -IdleTimeout 3600000 -SkipCACheck -SkipCNCheck -SkipRevocationCheck");
        sb.AppendLine($"$session = New-PSSession -ComputerName '{PsQuote(site.ServerAddress ?? string.Empty)}' -Port {port} -Credential $cred -Authentication Negotiate -UseSSL:{useSsl} -SessionOption $opt");
        sb.AppendLine("try {");
        sb.Append(body);
        sb.AppendLine("}");
        sb.AppendLine("finally {");
        sb.AppendLine("    if ($session) { Remove-PSSession -Session $session -ErrorAction SilentlyContinue }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    // ---------------------------------------------------------------------
    // Ejecución de PowerShell
    // ---------------------------------------------------------------------

    private async Task<string> RunScriptAsync(DeploySite site, string body, CancellationToken cancellationToken)
    {
        var script = BuildScript(site, body);
        var scriptPath = Path.Combine(Path.GetTempPath(), $"dm-winrm-{Guid.NewGuid():N}.ps1");

        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);
        try
        {
            return await ExecutePowerShellAsync(scriptPath, site, cancellationToken);
        }
        finally
        {
            TryDeleteFile(scriptPath);
        }
    }

    private async Task<string> ExecutePowerShellAsync(string scriptPath, DeploySite site, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ResolvePowerShell(),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.Environment["DM_WINRM_USER"] = site.Username ?? string.Empty;
        startInfo.Environment["DM_WINRM_PASSWORD"] = site.PasswordEncrypted ?? string.Empty;

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        if (!process.Start())
            throw new InvalidOperationException("No se pudo iniciar PowerShell para ejecutar WinRM.");

        var stdoutTask = ReadAsync(process.StandardOutput, stdout);
        var stderrTask = ReadAsync(process.StandardError, stderr);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ScriptTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"La operación WinRM excedió el tiempo máximo de {ScriptTimeout.TotalMinutes} minutos.");
        }

        await Task.WhenAll(stdoutTask, stderrTask);

        var output = stdout.ToString();
        var error = stderr.ToString();

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(error) ? output : error;
            throw new InvalidOperationException(
                $"WinRM falló (exit {process.ExitCode}): {Redact(detail.Trim(), site.PasswordEncrypted)}");
        }

        if (!string.IsNullOrWhiteSpace(error))
            _logger.LogDebug("WinRM stderr: {Error}", Redact(error.Trim(), site.PasswordEncrypted));

        return output;
    }

    private static async Task ReadAsync(StreamReader reader, StringBuilder buffer)
    {
        var chunk = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(chunk, 0, chunk.Length)) > 0)
            buffer.Append(chunk, 0, read);
    }

    private static string ResolvePowerShell()
    {
        var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!string.IsNullOrWhiteSpace(systemDir))
        {
            var fullPath = Path.Combine(systemDir, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(fullPath))
                return fullPath;
        }

        return "powershell.exe";
    }

    private static int ExtractMetric(string output, string key)
    {
        var match = Regex.Match(output, $@"{Regex.Escape(key)}=(\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : 0;
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private async Task<DeploySite> GetSiteAsync(Guid siteId, CancellationToken cancellationToken)
    {
        var site = await _unitOfWork.Repository<DeploySite>().GetByIdAsync(siteId, cancellationToken);
        if (site is null)
            throw new InvalidOperationException($"Site {siteId} not found.");

        if (string.IsNullOrWhiteSpace(site.ServerAddress))
            throw new InvalidOperationException($"ServerAddress no configurado para el sitio '{site.Code}'.");
        if (string.IsNullOrWhiteSpace(site.Username))
            throw new InvalidOperationException($"Username no configurado para el sitio '{site.Code}'.");
        if (string.IsNullOrWhiteSpace(site.PasswordEncrypted))
            throw new InvalidOperationException($"Password no configurado para el sitio '{site.Code}'.");
        if (string.IsNullOrWhiteSpace(site.AppPoolName))
            throw new InvalidOperationException($"AppPoolName no configurado para el sitio '{site.Code}'.");
        if (string.IsNullOrWhiteSpace(site.RootPath))
            throw new InvalidOperationException($"RootPath no configurado para el sitio '{site.Code}'.");

        return site;
    }

    private async Task Log(Guid jobId, string level, string message, CancellationToken cancellationToken)
    {
        var log = new DeployLog
        {
            DeployJobId = jobId,
            Level = level,
            Message = message,
        };
        await _unitOfWork.Repository<DeployLog>().AddAsync(log, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }

    private static string PsQuote(string value) => (value ?? string.Empty).Replace("'", "''");

    private static string Redact(string value, string? secret)
    {
        if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(secret))
            return value;
        return value.Replace(secret, "***", StringComparison.Ordinal);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private sealed record BackupPair(string Src, string Backup);
    private sealed record StagingItem(string? LocalSource, string Destination, string Action, string? StagedRelative = null);
}
