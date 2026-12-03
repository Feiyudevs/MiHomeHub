// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.ViewModels;

/// <summary>安装位置选择窗里的一行：常用位置、盘符或当前目录下的子文件夹。</summary>
public sealed class FolderEntry
{
    public FolderEntry(string name, string path, bool isDrive = false)
    {
        Name = name;
        Path = path;
        IsDrive = isDrive;
    }

    public string Name { get; }

    public string Path { get; }

    public bool IsDrive { get; }
}
