using HongChuangLink.Host;

namespace HongChuangLink.App.Services;

public sealed record ReverseShareSnapshot(
    string State,
    string? OfferId = null,
    string? FileName = null,
    long? Size = null,
    string? Sha256 = null,
    int? ChunkSize = null,
    long TransferredBytes = 0,
    bool IsTransferActive = false,
    bool IsTransferCompleted = false,
    int? QueueIndex = null,
    int? QueueTotal = null)
{
    public bool IsActive => string.Equals(State, "active", StringComparison.OrdinalIgnoreCase);

    public static ReverseShareSnapshot None() => new("none");
}

/// <summary>
/// Bridges WinUI 3 MainWindow actions to DiagnosticsHostService reverse-transfer methods
/// defined in protocol/reverse-transfer.md (PublishShareAsync / CancelShareAsync / GetShareStatus)
/// without implementing network or HTTP share logic in UI code.
/// </summary>
public static class ReverseShareBridge
{
    public static ReverseShareSnapshot GetStatus(DiagnosticsHostService host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return MapStatus(host.GetShareStatus());
    }

    public static async Task<ReverseShareSnapshot> PublishAsync(
        DiagnosticsHostService host,
        string selectedFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        var status = await host.PublishShareAsync(selectedFilePath, cancellationToken).ConfigureAwait(false);
        return MapStatus(status);
    }

    /// <summary>
    /// 发布多文件、文件夹或单个普通文件；单文件直通原路径，多文件/文件夹自动打包为 ZIP 后发布。
    /// </summary>
    public static async Task<ReverseShareSnapshot> PublishPathsAsync(
        DiagnosticsHostService host,
        IReadOnlyList<string> paths,
        IProgress<SharePackageProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int? queueIndex = null, int? queueTotal = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        var status = await host.PublishPathsAsync(paths, progress, cancellationToken, queueIndex, queueTotal)
            .ConfigureAwait(false);
        return MapStatus(status);
    }

    public static async Task<ReverseShareSnapshot> CancelAsync(
        DiagnosticsHostService host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        var status = await host.CancelShareAsync(cancellationToken).ConfigureAwait(false);
        return MapStatus(status);
    }

    private static ReverseShareSnapshot MapStatus(ShareStatus status) =>
        new(
            State: status.State,
            OfferId: status.OfferId,
            FileName: status.FileName,
            Size: status.Size,
            Sha256: status.Sha256,
            ChunkSize: status.ChunkSize,
            TransferredBytes: status.TransferredBytes,
            IsTransferActive: status.IsTransferActive,
            IsTransferCompleted: status.IsTransferCompleted,
            QueueIndex: status.QueueIndex,
            QueueTotal: status.QueueTotal);
}
