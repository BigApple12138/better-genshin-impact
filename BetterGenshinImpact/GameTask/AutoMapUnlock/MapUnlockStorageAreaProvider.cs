using System.Collections.Generic;
using BetterGenshinImpact.Infrastructure.Storage;

namespace BetterGenshinImpact.GameTask.AutoMapUnlock;

/// <summary>
/// 将自动开图进度目录登记到统一存储空间管理（用户数据，需确认后清除，不参与一键清理）。
/// </summary>
public sealed class MapUnlockStorageAreaProvider : IStorageAreaProvider
{
    /// <inheritdoc />
    public IEnumerable<StorageArea> GetAreas()
    {
        yield return new StorageArea("user:map-unlock", "自动开图进度", StorageGroup.UserData, [MapUnlockProgressStore.DefaultDirectory])
        {
            Description = "自动开图与探索任务记录的已解锁七天神像和锚点 ID",
            CleanupEffect = "清除后下次开图会重新遍历全部点位",
            RequiresConfirmation = true,
            IncludedInQuickCleanup = false
        };
    }
}
