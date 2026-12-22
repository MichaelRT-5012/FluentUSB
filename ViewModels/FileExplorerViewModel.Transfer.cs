using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentUSB.Services;

namespace FluentUSB.ViewModels;

/// <summary>文件浏览器的复制/移动计划、重名冲突比对与执行。</summary>
public partial class FileExplorerViewModel
{
    // ---------- 重名冲突对话框 ----------

    /// <summary>是否显示重名冲突处理浮层。</summary>
    [ObservableProperty]
    private bool _isConflictPromptVisible;

    /// <summary>勾选后，修改某一项的处理方式会同步应用到它后面的所有重名项。</summary>
    [ObservableProperty]
    private bool _applyChoiceToRemaining;

    /// <summary>当前需要用户决定的重名项目。</summary>
    public ObservableCollection<FileConflictItem> ConflictItems { get; } = [];

    public string ConflictPromptTitle
    {
        get
        {
            var count = ConflictItems.Count;
            if (count == 0)
                return "有重名项目";

            if (ConflictItems.All(i => !i.IsDirectory))
                return $"有 {count} 个重名文件";

            if (ConflictItems.All(i => i.IsDirectory))
                return $"有 {count} 个重名文件夹";

            return $"有 {count} 个重名项目";
        }
    }

    private TaskCompletionSource<IReadOnlyDictionary<string, FileConflictChoice>?>? _conflictTcs;
    private bool _propagatingConflictChoice;

    partial void OnIsConflictPromptVisibleChanged(bool value) => RaiseCommandStates();

    [RelayCommand]
    private void ReplaceAllConflicts() => CompleteConflicts(FileConflictChoice.Replace);

    [RelayCommand]
    private void SkipAllConflicts() => CompleteConflicts(FileConflictChoice.Skip);

    [RelayCommand]
    private void KeepBothAllConflicts() => CompleteConflicts(FileConflictChoice.KeepBoth);

    [RelayCommand]
    private void ConfirmConflicts()
    {
        var result = ConflictItems.ToDictionary(
            item => item.DestinationPath,
            item => item.Choice,
            StringComparer.OrdinalIgnoreCase);
        CompleteConflicts(result);
    }

    [RelayCommand]
    private void CancelConflicts() => CompleteConflicts(null);

    /// <summary>窗口关闭时取消尚未处理完的冲突对话框，避免传输任务一直等待。</summary>
    public void CancelConflictPrompt() => CompleteConflicts(null);

    private void CompleteConflicts(FileConflictChoice choice)
    {
        var result = ConflictItems.ToDictionary(
            item => item.DestinationPath,
            _ => choice,
            StringComparer.OrdinalIgnoreCase);
        CompleteConflicts(result);
    }

    private void CompleteConflicts(IReadOnlyDictionary<string, FileConflictChoice>? result)
    {
        var tcs = _conflictTcs;
        if (tcs is null)
            return;

        _conflictTcs = null;
        tcs.TrySetResult(result);
    }

    private async Task<IReadOnlyDictionary<string, FileConflictChoice>?> PromptConflictsAsync(
        IReadOnlyList<FileConflictItem> conflicts)
    {
        ConflictItems.Clear();
        foreach (var item in conflicts)
        {
            item.Choice = FileConflictChoice.KeepBoth;
            item.ChoiceChanged += OnConflictItemChoiceChanged;
            ConflictItems.Add(item);
        }

        ApplyChoiceToRemaining = false;
        OnPropertyChanged(nameof(ConflictPromptTitle));
        IsConflictPromptVisible = true;

        var tcs = new TaskCompletionSource<IReadOnlyDictionary<string, FileConflictChoice>?>();
        _conflictTcs = tcs;

        try
        {
            return await tcs.Task;
        }
        finally
        {
            IsConflictPromptVisible = false;
            ApplyChoiceToRemaining = false;
            ConflictItems.Clear();
            if (ReferenceEquals(_conflictTcs, tcs))
                _conflictTcs = null;
        }
    }

    private void OnConflictItemChoiceChanged(FileConflictItem item)
    {
        if (!ApplyChoiceToRemaining || _propagatingConflictChoice)
            return;

        var index = ConflictItems.IndexOf(item);
        if (index < 0 || index == ConflictItems.Count - 1)
            return;

        // 勾选「对剩余项都这样」时，把当前项的选择同步给它后面的项目
        _propagatingConflictChoice = true;
        try
        {
            for (var i = index + 1; i < ConflictItems.Count; i++)
                ConflictItems[i].Choice = item.Choice;
        }
        finally
        {
            _propagatingConflictChoice = false;
        }
    }

    // ---------- 传输计划与重名比对 ----------

    private sealed class TransferNode
    {
        public required string Source { get; init; }

        /// <summary>目标位置中对应的路径（重名时是已存在的路径）。</summary>
        public required string Destination { get; init; }

        public bool IsDirectory { get; init; }

        /// <summary>目标文件夹已存在，需要合并内容（本身不算冲突项）。</summary>
        public bool IsMerge { get; init; }

        /// <summary>目标位置已存在且无法合并，需要用户决定处理方式。</summary>
        public bool IsConflict { get; init; }

        public FileConflictItem? Conflict { get; set; }

        public List<TransferNode> Children { get; } = [];

        public long SizeBytes { get; set; }

        public int ItemCount { get; set; }
    }

    private sealed class TransferPlan
    {
        public List<TransferNode> Roots { get; } = [];

        public List<FileConflictItem> Conflicts { get; } = [];

        public IReadOnlyDictionary<string, FileConflictChoice> Choices { get; set; } =
            new Dictionary<string, FileConflictChoice>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class TransferContext
    {
        public required bool IsCut { get; init; }
        public required IReadOnlyDictionary<string, FileConflictChoice> Choices { get; init; }
        public required long TotalBytes { get; init; }
        public required int TotalItems { get; init; }
        public required OperationReporter Reporter { get; init; }
        public required byte[] Buffer { get; init; }
        public required CancellationToken Token { get; init; }

        public long DoneBytes;
        public int DoneItems;
        public int Succeeded;
        public int Failed;
    }

    private TransferPlan BuildTransferPlan(IReadOnlyList<PastePlan> plans, string targetDirectory,
        CancellationToken token)
    {
        var plan = new TransferPlan();

        foreach (var paste in plans)
        {
            token.ThrowIfCancellationRequested();

            var name = Path.GetFileName(paste.Source.TrimEnd(Path.DirectorySeparatorChar));
            if (string.IsNullOrEmpty(name))
                continue;

            var destination = Path.Combine(targetDirectory, name);
            plan.Roots.Add(BuildTransferNode(paste.Source, destination, paste.IsDirectory, name, plan, token));
        }

        return plan;
    }

    private TransferNode BuildTransferNode(string source, string destination, bool isDirectory,
        string displayPath, TransferPlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var destinationIsDirectory = Directory.Exists(destination);
        var destinationExists = destinationIsDirectory || File.Exists(destination);

        if (!destinationExists)
        {
            var node = new TransferNode
            {
                Source = source,
                Destination = destination,
                IsDirectory = isDirectory,
            };
            CountNodeSource(node, token);
            return node;
        }

        // 两边都是文件夹：进入内部递归比对，目标文件夹里独有的文件保持不动
        if (isDirectory && destinationIsDirectory)
        {
            List<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(source).EnumerateFileSystemInfos().ToList();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error($"比对文件夹失败，将按重名项目处理：{source}", ex);
                return CreateConflictNode(source, destination, isDirectory, displayPath, plan, token);
            }

            var mergeNode = new TransferNode
            {
                Source = source,
                Destination = destination,
                IsDirectory = true,
                IsMerge = true,
            };

            foreach (var info in children)
            {
                token.ThrowIfCancellationRequested();

                var childIsDirectory = info is DirectoryInfo;
                var childSource = info.FullName;
                var childDestination = Path.Combine(destination, info.Name);
                var childDisplay = $"{displayPath}\\{info.Name}";

                var childNode = BuildTransferNode(childSource, childDestination, childIsDirectory,
                    childDisplay, plan, token);
                mergeNode.Children.Add(childNode);
                mergeNode.SizeBytes += childNode.SizeBytes;
                mergeNode.ItemCount += childNode.ItemCount;
            }

            return mergeNode;
        }

        return CreateConflictNode(source, destination, isDirectory, displayPath, plan, token);
    }

    private TransferNode CreateConflictNode(string source, string destination, bool isDirectory,
        string displayPath, TransferPlan plan, CancellationToken token)
    {
        var node = new TransferNode
        {
            Source = source,
            Destination = destination,
            IsDirectory = isDirectory,
            IsConflict = true,
        };
        CountNodeSource(node, token);

        var item = new FileConflictItem(source, destination, displayPath, isDirectory);
        node.Conflict = item;
        plan.Conflicts.Add(item);
        return node;
    }

    private void CountNodeSource(TransferNode node, CancellationToken token)
    {
        try
        {
            if (node.IsDirectory)
            {
                long bytes = 0;
                var items = 0;
                CountDirectory(node.Source, ref bytes, ref items, token);
                node.SizeBytes = bytes;
                node.ItemCount = items;
            }
            else
            {
                node.ItemCount = 1;
                try { node.SizeBytes = new FileInfo(node.Source).Length; }
                catch { node.SizeBytes = 0; }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"统计项目大小失败，将继续尝试：{node.Source}", ex);
        }
    }

    // ---------- 传输执行 ----------

    private (int Succeeded, int Failed) ExecuteTransferPlan(TransferPlan plan, bool isCut,
        IProgress<FileOperationProgress> progress, CancellationToken token)
    {
        var (totalBytes, totalItems) = ComputeTotals(plan.Roots, plan.Choices);
        var context = new TransferContext
        {
            IsCut = isCut,
            Choices = plan.Choices,
            TotalBytes = totalBytes,
            TotalItems = totalItems,
            Reporter = new OperationReporter(progress),
            Buffer = new byte[1024 * 1024],
            Token = token,
        };

        context.Reporter.Report("准备完成", 0, totalBytes, 0, totalItems, force: true);

        foreach (var root in plan.Roots)
        {
            WaitIfPaused(token);
            ExecuteNode(root, context);
        }

        return (context.Succeeded, context.Failed);
    }

    private static (long Bytes, int Items) ComputeTotals(IEnumerable<TransferNode> nodes,
        IReadOnlyDictionary<string, FileConflictChoice> choices)
    {
        long bytes = 0;
        var items = 0;

        void Accumulate(TransferNode node)
        {
            if (node.IsConflict)
            {
                if (LookupChoice(node, choices) == FileConflictChoice.Skip)
                    return;

                bytes += node.SizeBytes;
                items += node.ItemCount;
                return;
            }

            if (node.IsMerge)
            {
                foreach (var child in node.Children)
                    Accumulate(child);
                return;
            }

            bytes += node.SizeBytes;
            items += node.ItemCount;
        }

        foreach (var node in nodes)
            Accumulate(node);

        return (bytes, items);
    }

    private static FileConflictChoice LookupChoice(TransferNode node,
        IReadOnlyDictionary<string, FileConflictChoice> choices) =>
        choices.TryGetValue(node.Destination, out var choice) ? choice : FileConflictChoice.KeepBoth;

    private void ExecuteNode(TransferNode node, TransferContext context)
    {
        WaitIfPaused(context.Token);

        if (node.IsMerge)
        {
            foreach (var child in node.Children)
                ExecuteNode(child, context);

            if (context.IsCut)
                TryDeleteEmptyDirectory(node.Source);
            else
                TrySetDirectoryLastWriteTime(node.Destination, node.Source);

            return;
        }

        if (node.IsConflict)
        {
            var choice = LookupChoice(node, context.Choices);
            if (choice == FileConflictChoice.Skip)
            {
                Log.Info($"跳过重名项目：{node.Destination}");
                return;
            }

            string destination;
            try
            {
                if (choice == FileConflictChoice.Replace)
                {
                    DeleteDestination(node.Destination);
                    destination = node.Destination;
                }
                else
                {
                    var parent = Path.GetDirectoryName(node.Destination) ?? string.Empty;
                    var name = Path.GetFileName(node.Destination);
                    destination = UniqueDestination(parent, name, node.IsDirectory);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.Failed++;
                Log.Error($"处理重名项目失败：{node.Destination}", ex);
                return;
            }

            TransferLeaf(node.Source, destination, node.IsDirectory, node.SizeBytes, node.ItemCount, context);
            return;
        }

        var target = node.Destination;
        if (File.Exists(target) || Directory.Exists(target))
        {
            // 同一批里有重名来源时，先完成的那个已经占用了名称，后到的自动改名并存
            var parent = Path.GetDirectoryName(target) ?? string.Empty;
            target = UniqueDestination(parent, Path.GetFileName(target), node.IsDirectory);
        }

        TransferLeaf(node.Source, target, node.IsDirectory, node.SizeBytes, node.ItemCount, context);
    }

    private void TransferLeaf(string source, string destination, bool isDirectory,
        long sizeBytes, int itemCount, TransferContext context)
    {
        var name = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar));

        try
        {
            var deleteSource = context.IsCut;

            if (context.IsCut)
            {
                try
                {
                    if (isDirectory)
                        Directory.Move(source, destination);
                    else
                        File.Move(source, destination);

                    context.DoneBytes += sizeBytes;
                    context.DoneItems += itemCount;
                    context.Succeeded++;
                    context.Reporter.Report($"正在移动 {name}", context.DoneBytes, context.TotalBytes,
                        context.DoneItems, context.TotalItems, force: true);
                    Log.Info($"已移动：{source} → {destination}");
                    return;
                }
                catch (IOException) when (!context.Token.IsCancellationRequested)
                {
                    // 跨卷等情况退化为复制后删除
                    deleteSource = true;
                }
            }

            if (isDirectory)
            {
                CopyDirectoryWithProgress(source, destination, ref context.DoneBytes, ref context.DoneItems,
                    context.TotalBytes, context.TotalItems, context.Reporter, context.Buffer, context.Token);
            }
            else
            {
                CopyFileWithProgress(source, destination, ref context.DoneBytes, ref context.DoneItems,
                    context.TotalBytes, context.TotalItems, context.Reporter, context.Buffer, context.Token);
            }

            if (deleteSource)
            {
                if (isDirectory)
                    Directory.Delete(source, recursive: true);
                else
                    File.Delete(source);
            }

            context.Succeeded++;
            Log.Info($"已{(context.IsCut ? "移动" : "复制")}：{source} → {destination}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            context.Failed++;
            Log.Error($"粘贴失败：{source}", ex);
        }
    }

    private static void DeleteDestination(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
            return;
        }

        if (!File.Exists(path))
            return;

        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);

        File.Delete(path);
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"清理已合并的空文件夹失败：{path}（{ex.Message}）");
        }
    }

    private static void TrySetDirectoryLastWriteTime(string destination, string source)
    {
        try
        {
            Directory.SetLastWriteTime(destination, Directory.GetLastWriteTime(source));
        }
        catch
        {
            // 时间戳同步失败不影响传输结果
        }
    }
}
