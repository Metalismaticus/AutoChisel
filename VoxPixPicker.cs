using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cairo;
using SkiaSharp;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Path = System.IO.Path;

namespace AutomaticChiselling
{
    internal sealed class VoxPixCandidate
    {
        public string Path = "";
        public string FileName = "";
        public bool FromImagesFolder;
        public bool IsFolder;
        public bool IsParent;
    }

    internal sealed class VoxPixPickerPage
    {
        public readonly List<VoxPixCandidate> Entries = new List<VoxPixCandidate>();
        public string Folder = "";
        public string DisplayPath = "";
        public bool AtPicturesRoot = true;
        public int Page;
        public int PageCount = 1;
        public int TotalEntries;
    }

    internal enum VoxPixPickError
    {
        None,
        MissingSource,
        UnsupportedType,
        TooLarge,
        Unreadable,
        CopyFailed
    }

    internal enum VoxPixHostPlatform
    {
        Unknown,
        Windows,
        Linux,
        MacOS
    }

    internal enum VoxPixNativePickerKind
    {
        Windows,
        Zenity,
        Kdialog,
        MacOsascript
    }

    internal sealed class VoxPixNativePickerSpec
    {
        public VoxPixNativePickerKind Kind;
        public string FileName = "";
        public readonly List<string> Arguments = new List<string>();
    }

    internal static class VoxPixNativePicker
    {
        private const string ImageFilterPatterns = "*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp";
        private const string ImageFilterSpaces = "*.png *.jpg *.jpeg *.bmp *.gif *.webp";

        internal static VoxPixHostPlatform CurrentHost()
        {
            if (OperatingSystem.IsWindows()) return VoxPixHostPlatform.Windows;
            if (OperatingSystem.IsMacOS()) return VoxPixHostPlatform.MacOS;
            if (OperatingSystem.IsLinux()) return VoxPixHostPlatform.Linux;
            return VoxPixHostPlatform.Unknown;
        }

        internal static VoxPixNativePickerSpec Detect(VoxPixHostPlatform platform, string imagesDir,
            string title, string pathEnv = null, Func<string, bool> exists = null)
        {
            if (string.IsNullOrWhiteSpace(imagesDir)) return null;
            exists = exists ?? File.Exists;
            if (platform == VoxPixHostPlatform.Windows)
                return new VoxPixNativePickerSpec { Kind = VoxPixNativePickerKind.Windows };
            if (platform == VoxPixHostPlatform.MacOS)
            {
                const string osascript = "/usr/bin/osascript";
                return exists(osascript) ? BuildMacSpec(osascript, imagesDir, title) : null;
            }
            if (platform == VoxPixHostPlatform.Linux)
            {
                string zenity = FindExecutableOnPath("zenity", pathEnv, exists);
                if (!string.IsNullOrEmpty(zenity)) return BuildZenitySpec(zenity, imagesDir, title);
                string kdialog = FindExecutableOnPath("kdialog", pathEnv, exists);
                if (!string.IsNullOrEmpty(kdialog)) return BuildKdialogSpec(kdialog, imagesDir, title);
            }
            return null;
        }

        internal static string FindExecutableOnPath(string name, string pathEnv, Func<string, bool> exists)
        {
            if (string.IsNullOrWhiteSpace(name) || exists == null) return "";
            if (pathEnv == null) pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string raw in pathEnv.Split(Path.PathSeparator))
            {
                string dir = (raw ?? "").Trim().Trim('"');
                if (dir.Length == 0) continue;
                try
                {
                    string candidate = Path.Combine(dir, name);
                    if (exists(candidate)) return candidate;
                }
                catch { }
            }
            return "";
        }

        internal static VoxPixNativePickerSpec BuildZenitySpec(string executable, string imagesDir, string title)
        {
            var spec = new VoxPixNativePickerSpec
            {
                Kind = VoxPixNativePickerKind.Zenity,
                FileName = executable
            };
            spec.Arguments.Add("--file-selection");
            spec.Arguments.Add("--title=" + (title ?? ""));
            spec.Arguments.Add("--filename=" + EnsureTrailingSeparator(imagesDir));
            spec.Arguments.Add("--file-filter=" + (title ?? "") + " | " + ImageFilterSpaces);
            return spec;
        }

        internal static VoxPixNativePickerSpec BuildKdialogSpec(string executable, string imagesDir, string title)
        {
            var spec = new VoxPixNativePickerSpec
            {
                Kind = VoxPixNativePickerKind.Kdialog,
                FileName = executable
            };
            spec.Arguments.Add("--title");
            spec.Arguments.Add(title ?? "");
            spec.Arguments.Add("--getopenfilename");
            spec.Arguments.Add(imagesDir);
            spec.Arguments.Add((title ?? "") + " (" + ImageFilterSpaces + ")");
            return spec;
        }

        internal static VoxPixNativePickerSpec BuildMacSpec(string executable, string imagesDir, string title)
        {
            var spec = new VoxPixNativePickerSpec
            {
                Kind = VoxPixNativePickerKind.MacOsascript,
                FileName = executable
            };
            string[] script =
            {
                "on run argv",
                "set targetDir to item 1 of argv",
                "set promptText to item 2 of argv",
                "set pickedFile to choose file with prompt promptText default location (POSIX file targetDir)",
                "return POSIX path of pickedFile",
                "end run"
            };
            for (int i = 0; i < script.Length; i++)
            {
                spec.Arguments.Add("-e");
                spec.Arguments.Add(script[i]);
            }
            spec.Arguments.Add(imagesDir);
            spec.Arguments.Add(title ?? "");
            return spec;
        }

        internal static string EnsureTrailingSeparator(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return "";
            char sep = Path.DirectorySeparatorChar;
            if (dir[dir.Length - 1] == sep || dir[dir.Length - 1] == Path.AltDirectorySeparatorChar) return dir;
            return dir + sep;
        }

        internal static string NormalizeOutput(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            return raw.TrimEnd('\r', '\n').Trim();
        }

        internal static string ShowWindowsFilePicker(string title, string startDir)
        {
            if (!OperatingSystem.IsWindows()) return null;
            IFileDialog dialog = null;
            IShellItem folder = null;
            IShellItem result = null;
            try
            {
                Guid clsid = ClsidFileOpenDialog;
                Guid iidDialog = IidFileDialog;
                if (CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxInprocServer, ref iidDialog, out dialog) != 0 ||
                    dialog == null)
                    return null;

                if (dialog.GetOptions(out uint options) == 0)
                    dialog.SetOptions(options | FosForceFileSystem | FosFileMustExist | FosPathMustExist);
                dialog.SetTitle(string.IsNullOrWhiteSpace(title) ? "Choose image" : title);
                var filters = new[]
                {
                    new ComDlgFilterSpec
                    {
                        Name = string.IsNullOrWhiteSpace(title) ? "Images" : title,
                        Spec = ImageFilterPatterns
                    }
                };
                dialog.SetFileTypes((uint)filters.Length, filters);

                if (!string.IsNullOrWhiteSpace(startDir))
                {
                    Guid iidShellItem = IidShellItem;
                    if (SHCreateItemFromParsingName(startDir, IntPtr.Zero, ref iidShellItem, out folder) == 0 &&
                        folder != null)
                        dialog.SetFolder(folder);
                }

                if (dialog.Show(IntPtr.Zero) != 0 || dialog.GetResult(out result) != 0 || result == null)
                    return null;
                if (result.GetDisplayName(SigdnFileSysPath, out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
                    return null;
                try { return Marshal.PtrToStringUni(ptr) ?? ""; }
                finally { Marshal.FreeCoTaskMem(ptr); }
            }
            catch { return null; }
            finally
            {
                ReleaseCom(result);
                ReleaseCom(folder);
                ReleaseCom(dialog);
            }
        }

        private static void ReleaseCom(object value)
        {
            if (value == null || !OperatingSystem.IsWindows()) return;
            try { if (Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
            catch { }
        }

        private const uint ClsCtxInprocServer = 0x1;
        private const uint FosForceFileSystem = 0x40;
        private const uint FosPathMustExist = 0x800;
        private const uint FosFileMustExist = 0x1000;
        private const uint SigdnFileSysPath = 0x80058000;
        private static readonly Guid ClsidFileOpenDialog = new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
        private static readonly Guid IidFileDialog = new Guid("42f85136-db7e-439c-85f1-e4075d135fc8");
        private static readonly Guid IidShellItem = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ComDlgFilterSpec
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string Name;
            [MarshalAs(UnmanagedType.LPWStr)] public string Spec;
        }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            [PreserveSig] int SetFileTypes(uint cFileTypes,
                [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] ComDlgFilterSpec[] rgFilterSpec);
            [PreserveSig] int SetFileTypeIndex(uint iFileType);
            [PreserveSig] int GetFileTypeIndex(out uint piFileType);
            [PreserveSig] int Advise(IntPtr pfde, out uint pdwCookie);
            [PreserveSig] int Unadvise(uint dwCookie);
            [PreserveSig] int SetOptions(uint fos);
            [PreserveSig] int GetOptions(out uint pfos);
            [PreserveSig] int SetDefaultFolder(IShellItem psi);
            [PreserveSig] int SetFolder(IShellItem psi);
            [PreserveSig] int GetFolder(out IShellItem ppsi);
            [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
            [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            [PreserveSig] int GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            [PreserveSig] int GetResult(out IShellItem ppsi);
            [PreserveSig] int AddPlace(IShellItem psi, int fdap);
            [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            [PreserveSig] int Close(int hr);
            [PreserveSig] int SetClientGuid(ref Guid guid);
            [PreserveSig] int ClearClientData();
            [PreserveSig] int SetFilter(IntPtr pFilter);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int GetParent(out IShellItem ppsi);
            [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
            [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath, IntPtr pbc, ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int CoCreateInstance(
            ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IFileDialog ppv);
    }

    public partial class ModelBrowserDialog
    {
        private const int VoxPixSlotCount = 6;
        private const double VoxPixTileHUnits = 68;
        private const double VoxPixGapUnits = 6;
        private const double VoxPixThumbUnits = 44;
        private const double VoxPixPadUnits = 8;
        private const double VoxPixTextGapUnits = 8;
        private const double VoxPixBadgeUnits = 14;
        private const double VoxPixBadgeOverlapUnits = 15;
        private const double VoxPixThumbTopUnits = 4;
        private const double VoxPixBadgeXUnits = VoxPixPadUnits + VoxPixThumbUnits - VoxPixBadgeOverlapUnits;
        private const double VoxPixBadgeTopUnits = VoxPixThumbTopUnits + 1;
        private const double VoxPixTitleRowUnits = 18;
        private const double VoxPixTitleTopUnits = VoxPixTileHUnits - VoxPixTitleRowUnits;
        private const double VoxPixEmptyIconUnits = 24;
        private const double VoxPixEmptyGapUnits = 6;
        internal const int VoxPixPickerPageSize = 100;

        private sealed class VoxPixSlotVisual
        {
            public string Key = "";
            public LoadedTexture Card;
            public LoadedTexture Thumb;
            public LoadedTexture Badge;
        }

        private readonly VoxPixSlotVisual[] voxPixSlotVisuals = new VoxPixSlotVisual[VoxPixSlotCount];
        private int voxPixPickerSlot = -1;
        private string voxPixPickerError = "";
        private List<VoxPixCandidate> voxPixPickerCandidates;
        private string voxPixPickerFolder = "";
        private int voxPixPickerPage;
        private int voxPixPickerPageCount = 1;
        private string voxPixPickerDisplayPath = "";
        private bool voxPixPickerAtPicturesRoot = true;
        private bool voxPixPickerDisposed;
        private readonly object voxPixNativeLock = new object();
        private Process voxPixNativeProcess;
        private int voxPixNativePickerSlot = -1;
        private int voxPixNativeGeneration;

        private void BuildVoxPixSlots(GuiElementContainer area, ref double y, double w)
        {
            voxPixPickerDisposed = false;
            EnsureVoxDefaults();
            double width = Math.Max(40, w);
            double gridH = 3 * VoxPixTileHUnits + 2 * VoxPixGapUnits;
            var gridBounds = ElementBounds.Fixed(0, y, width, gridH);
            area.Add(new VoxPixSlotsElement(capi, this, gridBounds));
            y += gridH + 4;
            if (voxPixPickerSlot >= 0 && voxPixPickerSlot < VoxPixSlotCount)
                BuildVoxPixPickerOptions(area, ref y, width);
            else if (!string.IsNullOrEmpty(voxPixPickerError))
            {
                AddVoxMessage(area, ref y, width, voxPixPickerError, 255, 145, 125);
                y += 2;
            }
        }

        private void BuildVoxPixPickerOptions(GuiElementContainer area, ref double y, double w)
        {
            int slot = voxPixPickerSlot;
            AddStudioFittedLabel(area, 0, y, w, 20,
                Lang.T("Choose image") + " — " + VoxViewTitle(slot),
                13, true, 255, 242, 214, 0.95);
            y += 24;
            if (voxPixPickerCandidates == null) LoadVoxPixPickerCandidates();

            if (!string.IsNullOrEmpty(voxPixPickerDisplayPath))
            {
                AddStudioFittedLabel(area, 0, y, w, 18,
                    Lang.T("Pictures") + " / " + voxPixPickerDisplayPath,
                    12, true, 139, 228, 197, 0.95);
                y += 20;
            }

            int shown = 0;
            bool imagesHeader = false, picturesHeader = false;
            if (voxPixPickerCandidates != null)
            {
                foreach (var candidate in voxPixPickerCandidates)
                {
                    if (!candidate.IsParent) shown++;
                    string icon = "image";
                    string label;
                    if (candidate.FromImagesFolder)
                    {
                        if (!imagesHeader)
                        {
                            AddStudioFittedLabel(area, 0, y, w, 18,
                                Lang.T("Images folder"), 12, true, 139, 228, 197, 0.95);
                            y += 20;
                            imagesHeader = true;
                        }
                        label = candidate.FileName;
                    }
                    else
                    {
                        if (voxPixPickerAtPicturesRoot && !picturesHeader)
                        {
                            AddStudioFittedLabel(area, 0, y, w, 18,
                                Lang.T("Pictures"), 12, true, 139, 228, 197, 0.95);
                            y += 20;
                            picturesHeader = true;
                        }
                        if (candidate.IsParent)
                        {
                            icon = "folder";
                            label = Lang.T("Up");
                        }
                        else if (candidate.IsFolder)
                        {
                            icon = "folder";
                            label = candidate.FileName;
                        }
                        else
                        {
                            label = candidate.FileName;
                        }
                    }
                    if (label.Length > 48) label = label.Substring(0, 47) + "…";
                    var captured = candidate;
                    area.Add(new VoxelButton(capi, label,
                        () => { OnVoxPixEntryClicked(captured); return true; },
                        ElementBounds.Fixed(0, y, w, 28), VoxelButtonStyle.Normal, 12f,
                        false, true, icon, 14f));
                    y += 32;
                }
            }
            if (voxPixPickerCandidates != null && shown == 0)
            {
                AddVoxMessage(area, ref y, w,
                    voxPixPickerAtPicturesRoot
                        ? Lang.T("No images found in autochisel/images/. Add 2–6 images first.")
                        : Lang.T("No images in this folder."),
                    166, 191, 224);
            }
            if (voxPixPickerPageCount > 1)
            {
                double half = Math.Max(40, (w - 6) / 2);
                area.Add(new VoxelButton(capi, Lang.T("Previous page"),
                    () => { ChangeVoxPixPickerPage(-1); return true; },
                    ElementBounds.Fixed(0, y, half, 28), VoxelButtonStyle.Normal, 12f,
                    false, voxPixPickerPage > 0));
                area.Add(new VoxelButton(capi, Lang.T("Next page"),
                    () => { ChangeVoxPixPickerPage(1); return true; },
                    ElementBounds.Fixed(half + 6, y, half, 28), VoxelButtonStyle.Normal, 12f,
                    false, voxPixPickerPage < voxPixPickerPageCount - 1));
                y += 30;
                AddStudioFittedLabel(area, 0, y, w, 18,
                    Lang.T("Page {0} of {1}")
                        .Replace("{0}", (voxPixPickerPage + 1).ToString(CultureInfo.InvariantCulture))
                        .Replace("{1}", voxPixPickerPageCount.ToString(CultureInfo.InvariantCulture)),
                    12, false, 196, 208, 224, 0.95);
                y += 20;
            }
            AddVoxMessage(area, ref y, w, voxPixPickerError, 255, 145, 125);
            area.Add(new VoxelButton(capi, Lang.T("Cancel"),
                () => { CloseVoxPixPicker(); SetupDialog(); return true; },
                ElementBounds.Fixed(0, y, w, 28), VoxelButtonStyle.Normal, 12f));
            y += 34;
        }

        private void LoadVoxPixPickerCandidates()
        {
            string imagesDir = "", picturesDir = "";
            try { imagesDir = GeneratorAssets.FolderPath("images"); } catch { }
            try { picturesDir = VoxPixPicturesDirectory(); } catch { }
            VoxPixPickerPage page;
            try
            {
                page = BuildVoxPixCandidatePage(imagesDir, picturesDir, voxPixPickerFolder,
                    voxPixPickerPage, VoxPixPickerPageSize);
            }
            catch
            {
                page = new VoxPixPickerPage();
            }
            voxPixPickerCandidates = page.Entries;
            voxPixPickerFolder = page.AtPicturesRoot ? "" : page.Folder;
            voxPixPickerPage = page.Page;
            voxPixPickerPageCount = page.PageCount;
            voxPixPickerDisplayPath = page.DisplayPath;
            voxPixPickerAtPicturesRoot = page.AtPicturesRoot;
        }

        internal static VoxPixPickerPage BuildVoxPixCandidatePage(string imagesDir, string picturesDir,
            string currentDir, int page, int pageSize)
        {
            if (pageSize < 1) pageSize = VoxPixPickerPageSize;
            var all = new List<VoxPixCandidate>();
            string root = "";
            bool hasRoot = false;
            try
            {
                if (!string.IsNullOrWhiteSpace(picturesDir))
                {
                    root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picturesDir));
                    hasRoot = root.Length > 0 && Directory.Exists(root);
                }
            }
            catch { hasRoot = false; root = ""; }

            string browse = "";
            if (hasRoot && !string.IsNullOrWhiteSpace(currentDir) &&
                TryResolveVoxPixSubfolder(root, currentDir, out string resolved, out bool strict) && strict)
                browse = resolved;
            bool atRoot = browse.Length == 0;

            if (atRoot)
            {
                foreach (string image in GeneratorAssets.ListImagesInFolder(imagesDir))
                    all.Add(MakeVoxPixCandidate(image, true));
                if (hasRoot)
                {
                    AddVoxPixFolderEntries(all, root);
                    foreach (string image in GeneratorAssets.ListImagesInFolder(root))
                        all.Add(MakeVoxPixCandidate(image, false));
                }
            }
            else
            {
                string parent = Path.GetDirectoryName(browse);
                bool parentIsRoot = string.IsNullOrEmpty(parent) ||
                    string.Equals(Path.TrimEndingDirectorySeparator(parent), root, VoxPixPathComparison);
                all.Add(new VoxPixCandidate
                {
                    IsParent = true,
                    Path = parentIsRoot ? "" : parent
                });
                AddVoxPixFolderEntries(all, browse);
                foreach (string image in GeneratorAssets.ListImagesInFolder(browse))
                    all.Add(MakeVoxPixCandidate(image, false));
            }

            string relativeFolder = atRoot ? "" : VoxPixRelativeFolder(root, browse);
            int total = all.Count;
            int pageCount = Math.Max(1, (total + pageSize - 1) / pageSize);
            if (page < 0) page = 0;
            if (page >= pageCount) page = pageCount - 1;
            var result = new VoxPixPickerPage
            {
                Folder = relativeFolder,
                DisplayPath = relativeFolder,
                AtPicturesRoot = atRoot,
                Page = page,
                PageCount = pageCount,
                TotalEntries = total
            };
            int start = page * pageSize;
            int end = Math.Min(total, start + pageSize);
            for (int i = start; i < end; i++) result.Entries.Add(all[i]);
            return result;
        }

        private static void AddVoxPixFolderEntries(List<VoxPixCandidate> all, string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            string[] dirs;
            try { dirs = Directory.GetDirectories(folder); }
            catch { return; }
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i];
                try
                {
                    if (!IsVoxPixDirectChild(dir, folder)) continue;
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
                    if (string.IsNullOrEmpty(name)) continue;
                    all.Add(new VoxPixCandidate
                    {
                        Path = Path.TrimEndingDirectorySeparator(dir),
                        FileName = name,
                        IsFolder = true
                    });
                }
                catch { }
            }
        }

        internal static bool TryResolveVoxPixSubfolder(string picturesDir, string requestedDir,
            out string resolved, out bool isStrictSubfolder)
        {
            resolved = "";
            isStrictSubfolder = false;
            if (string.IsNullOrWhiteSpace(picturesDir) || string.IsNullOrWhiteSpace(requestedDir))
                return false;
            try
            {
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picturesDir));
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return false;
                string normalized = requestedDir.Trim().Replace('\\', '/');
                foreach (string segment in normalized.Split('/'))
                {
                    if (segment == "..") return false;
                }
                string candidate = Path.GetFullPath(Path.Combine(root,
                    normalized.Replace('/', Path.DirectorySeparatorChar)));
                candidate = Path.TrimEndingDirectorySeparator(candidate);
                if (string.Equals(candidate, root, VoxPixPathComparison))
                {
                    resolved = root;
                    return true;
                }
                string relative = Path.GetRelativePath(root, candidate);
                if (string.IsNullOrWhiteSpace(relative) || relative == "." ||
                    Path.IsPathRooted(relative) || relative == ".." ||
                    relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    relative.StartsWith("../", StringComparison.Ordinal))
                    return false;
                string current = root;
                foreach (string segment in relative.Split(
                    new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries))
                {
                    if (segment == "." || segment == "..") return false;
                    current = Path.Combine(current, segment);
                    if (!Directory.Exists(current)) return false;
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                }
                resolved = candidate;
                isStrictSubfolder = true;
                return true;
            }
            catch
            {
                resolved = "";
                isStrictSubfolder = false;
                return false;
            }
        }

        private static string VoxPixRelativeFolder(string root, string folder)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(folder)) return "";
                string relative = Path.GetRelativePath(root, folder);
                if (string.IsNullOrWhiteSpace(relative) || relative == ".") return "";
                return relative.Replace('\\', '/');
            }
            catch { return ""; }
        }

        private static VoxPixCandidate MakeVoxPixCandidate(string path, bool fromImagesFolder)
        {
            return new VoxPixCandidate
            {
                Path = path ?? "",
                FileName = Path.GetFileName(path ?? ""),
                FromImagesFolder = fromImagesFolder
            };
        }

        internal static string VoxPixPicturesDirectory()
        {
            try
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (string.IsNullOrWhiteSpace(dir))
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrWhiteSpace(home)) dir = Path.Combine(home, "Pictures");
                }
                return string.IsNullOrWhiteSpace(dir) ? "" : dir;
            }
            catch { return ""; }
        }

        private void OnVoxPixSlotClicked(int slot)
        {
            if (slot < 0 || slot >= VoxPixSlotCount || voxMode != VOX_MODE_PIXHULL) return;
            EnsureVoxDefaults();
            bool hadError = !string.IsNullOrEmpty(voxPixPickerError);
            voxPixPickerError = "";
            if (voxPixNativePickerSlot >= 0)
            {
                if (hadError) { needsRecompose = true; SetupDialog(); }
                return;
            }
            if (TryStartVoxPixNativePicker(slot))
            {
                if (hadError) { needsRecompose = true; SetupDialog(); }
                return;
            }
            if (voxPixPickerSlot == slot)
            {
                CloseVoxPixPicker();
            }
            else
            {
                voxPixPickerSlot = slot;
                voxPixPickerFolder = "";
                voxPixPickerPage = 0;
                LoadVoxPixPickerCandidates();
            }
            needsRecompose = true;
            SetupDialog();
        }

        private bool TryStartVoxPixNativePicker(int slot)
        {
            string imagesDir;
            try { imagesDir = GeneratorAssets.FolderPath("images"); }
            catch { return false; }
            if (string.IsNullOrWhiteSpace(imagesDir)) return false;
            string title = Lang.T("Choose image");
            VoxPixNativePickerSpec spec = VoxPixNativePicker.Detect(
                VoxPixNativePicker.CurrentHost(), imagesDir, title);
            if (spec == null) return false;

            int generation = ++voxPixNativeGeneration;
            voxPixNativePickerSlot = slot;
            if (spec.Kind == VoxPixNativePickerKind.Windows)
            {
                var thread = new Thread(() =>
                {
                    string picked = null;
                    try { picked = VoxPixNativePicker.ShowWindowsFilePicker(title, imagesDir); }
                    catch { picked = null; }
                    PostVoxPixNativeResult(generation, slot, picked);
                });
                if (OperatingSystem.IsWindows())
                {
                    try { thread.SetApartmentState(ApartmentState.STA); } catch { }
                }
                thread.IsBackground = true;
                thread.Name = "AutoChiselVoxPixPicker";
                try { thread.Start(); }
                catch
                {
                    voxPixNativePickerSlot = -1;
                    voxPixNativeGeneration++;
                    return false;
                }
                return true;
            }

            var psi = new ProcessStartInfo
            {
                FileName = spec.FileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            for (int i = 0; i < spec.Arguments.Count; i++)
                psi.ArgumentList.Add(spec.Arguments[i]);
            Process proc = null;
            try
            {
                proc = new Process { StartInfo = psi };
                proc.Start();
            }
            catch
            {
                try { proc?.Dispose(); } catch { }
                voxPixNativePickerSlot = -1;
                voxPixNativeGeneration++;
                return false;
            }

            bool cancelled;
            lock (voxPixNativeLock)
            {
                cancelled = voxPixNativeGeneration != generation || voxPixPickerDisposed;
                if (!cancelled) voxPixNativeProcess = proc;
            }
            if (cancelled)
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch { }
                try { proc.Dispose(); } catch { }
                return true;
            }

            _ = Task.Run(async () =>
            {
                string picked = null;
                try
                {
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    var errTask = proc.StandardError.ReadToEndAsync();
                    await proc.WaitForExitAsync().ConfigureAwait(false);
                    string stdout = await outTask.ConfigureAwait(false);
                    await errTask.ConfigureAwait(false);
                    if (proc.ExitCode == 0)
                        picked = VoxPixNativePicker.NormalizeOutput(stdout);
                }
                catch { picked = null; }
                finally
                {
                    lock (voxPixNativeLock)
                    {
                        if (ReferenceEquals(voxPixNativeProcess, proc)) voxPixNativeProcess = null;
                    }
                    try { proc.Dispose(); } catch { }
                    PostVoxPixNativeResult(generation, slot, picked);
                }
            });
            return true;
        }

        private void PostVoxPixNativeResult(int generation, int slot, string pickedPath)
        {
            if (voxPixPickerDisposed) return;
            ICoreClientAPI api = capi;
            if (api?.Event == null) return;
            try
            {
                api.Event.EnqueueMainThreadTask(
                    () => OnVoxPixNativeResult(generation, slot, pickedPath),
                    "autochiselVoxPixNativePicker");
            }
            catch { }
        }

        internal static bool IsCurrentVoxPixNativeResult(bool disposed, string mode, int generation,
            int activeGeneration, int slot, int activeSlot)
        {
            return !disposed && mode == VOX_MODE_PIXHULL &&
                generation == activeGeneration && activeSlot == slot;
        }

        private void OnVoxPixNativeResult(int generation, int slot, string pickedPath)
        {
            if (!IsCurrentVoxPixNativeResult(voxPixPickerDisposed, voxMode, generation,
                    voxPixNativeGeneration, slot, voxPixNativePickerSlot))
                return;
            voxPixNativePickerSlot = -1;
            lock (voxPixNativeLock) { voxPixNativeProcess = null; }
            if (string.IsNullOrWhiteSpace(pickedPath)) return;

            string imagesDir;
            try { imagesDir = GeneratorAssets.FolderPath("images"); }
            catch
            {
                voxPixPickerError = VoxPixPickErrorMessage(VoxPixPickError.CopyFailed);
                needsRecompose = true;
                SetupDialog();
                return;
            }
            EnsureVoxDefaults();
            if (!ApplyVoxPixNativePick(voxPixPaths, slot, pickedPath, imagesDir,
                    VoxPixPicturesDirectory(), out VoxPixPickError error))
            {
                voxPixPickerError = VoxPixPickErrorMessage(error);
                needsRecompose = true;
                SetupDialog();
                return;
            }
            CloseVoxPixPicker();
            ClearVoxPixSlotVisual(slot);
            OnVoxPixParametersChanged();
            SetupDialog();
        }

        private void CancelVoxPixNativePicker()
        {
            Process proc;
            lock (voxPixNativeLock)
            {
                voxPixNativeGeneration++;
                voxPixNativePickerSlot = -1;
                proc = voxPixNativeProcess;
                voxPixNativeProcess = null;
            }
            if (proc == null) return;
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        }

        private void OnVoxPixEntryClicked(VoxPixCandidate candidate)
        {
            if (candidate == null) return;
            if (candidate.IsParent || candidate.IsFolder)
            {
                voxPixPickerFolder = candidate.Path ?? "";
                voxPixPickerPage = 0;
                voxPixPickerError = "";
                voxPixPickerCandidates = null;
                LoadVoxPixPickerCandidates();
                needsRecompose = true;
                SetupDialog();
                return;
            }
            OnVoxPixCandidatePicked(candidate);
        }

        private void ChangeVoxPixPickerPage(int delta)
        {
            int target = voxPixPickerPage + delta;
            if (target < 0 || target >= voxPixPickerPageCount) return;
            voxPixPickerPage = target;
            voxPixPickerError = "";
            voxPixPickerCandidates = null;
            LoadVoxPixPickerCandidates();
            needsRecompose = true;
            SetupDialog();
        }

        private void OnVoxPixCandidatePicked(VoxPixCandidate candidate)
        {
            int slot = voxPixPickerSlot;
            if (candidate == null || slot < 0 || slot >= VoxPixSlotCount || voxMode != VOX_MODE_PIXHULL) return;
            string imagesDir;
            try { imagesDir = GeneratorAssets.FolderPath("images"); }
            catch
            {
                voxPixPickerError = VoxPixPickErrorMessage(VoxPixPickError.CopyFailed);
                needsRecompose = true;
                SetupDialog();
                return;
            }
            EnsureVoxDefaults();
            if (!TryImportVoxPixSlot(voxPixPaths, slot, candidate.Path, imagesDir,
                    VoxPixPicturesDirectory(), out VoxPixPickError error))
            {
                voxPixPickerError = VoxPixPickErrorMessage(error);
                needsRecompose = true;
                SetupDialog();
                return;
            }
            CloseVoxPixPicker();
            ClearVoxPixSlotVisual(slot);
            OnVoxPixParametersChanged();
            SetupDialog();
        }

        private void ClearVoxPixSlot(int slot)
        {
            if (slot < 0 || slot >= VoxPixSlotCount) return;
            if (voxPixNativePickerSlot >= 0) CancelVoxPixNativePicker();
            EnsureVoxDefaults();
            VoxPixClearSlotPath(voxPixPaths, slot);
            if (voxPixPickerSlot == slot) CloseVoxPixPicker();
            ClearVoxPixSlotVisual(slot);
            OnVoxPixParametersChanged();
            voxPixPickerError = "";
            SetupDialog();
        }

        private void CloseVoxPixPicker()
        {
            voxPixPickerSlot = -1;
            voxPixPickerCandidates = null;
            voxPixPickerFolder = "";
            voxPixPickerPage = 0;
            voxPixPickerPageCount = 1;
            voxPixPickerDisplayPath = "";
            voxPixPickerAtPicturesRoot = true;
            voxPixPickerError = "";
        }

        private void DisposeVoxPixPicker()
        {
            voxPixPickerDisposed = true;
            CancelVoxPixNativePicker();
            for (int i = 0; i < voxPixSlotVisuals.Length; i++)
                ClearVoxPixSlotVisual(i);
            CloseVoxPixPicker();
        }

        private static string VoxPixPickErrorMessage(VoxPixPickError error)
        {
            switch (error)
            {
                case VoxPixPickError.MissingSource: return Lang.T("The image file was not found.");
                case VoxPixPickError.UnsupportedType: return Lang.T("Unsupported image format. Use PNG, JPG, BMP, GIF or WebP.");
                case VoxPixPickError.TooLarge: return Lang.T("The image is too large.");
                case VoxPixPickError.CopyFailed: return Lang.T("The image could not be copied to autochisel/images/.");
                case VoxPixPickError.Unreadable: return Lang.T("The image could not be read.");
                default: return "";
            }
        }

        internal static bool ApplyVoxPixNativePick(string[] paths, int slot, string pickedPath,
            string imagesDir, string picturesDir, out VoxPixPickError error)
        {
            error = VoxPixPickError.None;
            if (string.IsNullOrWhiteSpace(pickedPath)) return false;
            return TryImportVoxPixSlot(paths, slot, pickedPath, imagesDir, picturesDir, out error, true);
        }

        internal static bool TryImportVoxPixSlot(string[] paths, int slot, string sourcePath,
            string imagesDir, string picturesDir, out VoxPixPickError error, bool allowNativeSource = false)
        {
            error = VoxPixPickError.None;
            if (paths == null || slot < 0 || slot >= paths.Length)
            {
                error = VoxPixPickError.CopyFailed;
                return false;
            }
            string prior = paths[slot];
            error = ImportVoxPixImage(sourcePath, imagesDir, picturesDir, out string imported, allowNativeSource);
            if (error != VoxPixPickError.None)
            {
                paths[slot] = prior;
                return false;
            }
            paths[slot] = imported;
            return true;
        }

        internal static VoxPixPickError ImportVoxPixImage(string sourcePath, string imagesDir,
            string picturesDir, out string importedPath, bool allowNativeSource = false)
        {
            importedPath = "";
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(imagesDir))
                return VoxPixPickError.MissingSource;
            string fullSource;
            try { fullSource = Path.GetFullPath(sourcePath); }
            catch { return VoxPixPickError.MissingSource; }
            if (!File.Exists(fullSource)) return VoxPixPickError.MissingSource;
            if (!GeneratorAssets.IsSupportedImagePath(fullSource)) return VoxPixPickError.UnsupportedType;
            if (!IsVoxPixSourceAllowed(fullSource, imagesDir, picturesDir, allowNativeSource))
                return VoxPixPickError.Unreadable;
            if (!TryReadVoxPixImageBytes(fullSource, out byte[] bytes, out VoxPixPickError readError))
                return readError;
            if (!TryDecodeVoxPixImageBytes(bytes, out SKBitmap bitmap, out VoxPixPickError decodeError))
                return decodeError;
            using (bitmap) { }

            string fullDir;
            try { fullDir = Path.GetFullPath(imagesDir); }
            catch { return VoxPixPickError.CopyFailed; }
            if (IsVoxPixDirectChild(fullSource, fullDir))
            {
                importedPath = fullSource;
                return VoxPixPickError.None;
            }

            string ext = Path.GetExtension(fullSource);
            string stem = VoxPixSafeStem(Path.GetFileName(fullSource));
            try { Directory.CreateDirectory(fullDir); }
            catch { return VoxPixPickError.CopyFailed; }
            for (int n = 1; n <= 10000; n++)
            {
                string name = n == 1 ? stem + ext : stem + "-" + n.ToString(CultureInfo.InvariantCulture) + ext;
                string target = Path.Combine(fullDir, name);
                bool created = false;
                try
                {
                    using (var dst = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        created = true;
                        dst.Write(bytes, 0, bytes.Length);
                    }
                    importedPath = target;
                    return VoxPixPickError.None;
                }
                catch (IOException) when (!created && File.Exists(target))
                {
                    // Never replace an existing image; try the next suffix.
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
                {
                    if (created)
                    {
                        try { File.Delete(target); } catch { }
                    }
                    return VoxPixPickError.CopyFailed;
                }
            }
            return VoxPixPickError.CopyFailed;
        }

        internal static bool IsVoxPixSourceAllowed(string sourcePath, string imagesDir, string picturesDir,
            bool allowNativeSource = false)
        {
            if (string.IsNullOrWhiteSpace(sourcePath)) return false;
            try
            {
                string fullSource = Path.GetFullPath(sourcePath);
                if (!File.Exists(fullSource)) return false;
                if ((File.GetAttributes(fullSource) & FileAttributes.ReparsePoint) != 0) return false;
                if (allowNativeSource) return true;
                if (!string.IsNullOrWhiteSpace(imagesDir) && IsVoxPixDirectChild(fullSource, imagesDir))
                    return true;
                return IsVoxPixFileInPictures(fullSource, picturesDir);
            }
            catch { return false; }
        }

        private static bool IsVoxPixFileInPictures(string fullSource, string picturesDir)
        {
            if (string.IsNullOrWhiteSpace(picturesDir)) return false;
            try
            {
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picturesDir));
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return false;
                string full = Path.GetFullPath(fullSource);
                string parent = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(parent)) return false;
                parent = Path.TrimEndingDirectorySeparator(parent);
                string expected = root;
                if (!string.Equals(parent, root, VoxPixPathComparison))
                {
                    if (!TryResolveVoxPixSubfolder(root, parent, out expected, out bool strict) || !strict)
                        return false;
                    if (!string.Equals(parent, expected, VoxPixPathComparison)) return false;
                }
                if (!IsVoxPixDirectChild(full, expected)) return false;
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return false;
                return true;
            }
            catch { return false; }
        }

        internal static bool TryReadVoxPixImageBitmap(string path, out SKBitmap bitmap, out VoxPixPickError error)
        {
            bitmap = null;
            if (!TryReadVoxPixImageBytes(path, out byte[] bytes, out error)) return false;
            return TryDecodeVoxPixImageBytes(bytes, out bitmap, out error);
        }

        private static bool TryReadVoxPixImageBytes(string path, out byte[] bytes, out VoxPixPickError error)
        {
            bytes = null;
            error = VoxPixPickError.MissingSource;
            if (string.IsNullOrWhiteSpace(path)) return false;
            string fullPath;
            try { fullPath = Path.GetFullPath(path); }
            catch { return false; }
            if (!File.Exists(fullPath)) return false;
            if (!GeneratorAssets.IsSupportedImagePath(fullPath))
            {
                error = VoxPixPickError.UnsupportedType;
                return false;
            }
            try
            {
                if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                {
                    error = VoxPixPickError.Unreadable;
                    return false;
                }
                using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    long length = stream.Length;
                    if (length <= 0)
                    {
                        error = VoxPixPickError.Unreadable;
                        return false;
                    }
                    if (length > VoxPixHull.MaxSourceBytes)
                    {
                        error = VoxPixPickError.TooLarge;
                        return false;
                    }
                    var buffer = new byte[(int)length];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0)
                        {
                            error = VoxPixPickError.Unreadable;
                            return false;
                        }
                        offset += read;
                    }
                    if (stream.ReadByte() != -1)
                    {
                        error = VoxPixPickError.TooLarge;
                        return false;
                    }
                    bytes = buffer;
                    error = VoxPixPickError.None;
                    return true;
                }
            }
            catch (FileNotFoundException) { error = VoxPixPickError.MissingSource; return false; }
            catch (DirectoryNotFoundException) { error = VoxPixPickError.MissingSource; return false; }
            catch { error = VoxPixPickError.Unreadable; return false; }
        }

        private static bool TryDecodeVoxPixImageBytes(byte[] bytes, out SKBitmap bitmap, out VoxPixPickError error)
        {
            bitmap = null;
            error = VoxPixPickError.Unreadable;
            if (bytes == null || bytes.Length == 0) return false;
            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var codec = SKCodec.Create(stream))
                {
                    if (codec == null) return false;
                    int width = codec.Info.Width, height = codec.Info.Height;
                    if (width <= 0 || height <= 0) return false;
                    if (!VoxPixHull.IsSourceSizeAllowed(width, height))
                    {
                        error = VoxPixPickError.TooLarge;
                        return false;
                    }
                    stream.Position = 0;
                    var decoded = SKBitmap.Decode(stream);
                    if (decoded == null) return false;
                    if (!VoxPixHull.IsSourceSizeAllowed(decoded.Width, decoded.Height))
                    {
                        decoded.Dispose();
                        error = VoxPixPickError.TooLarge;
                        return false;
                    }
                    bitmap = decoded;
                    error = VoxPixPickError.None;
                    return true;
                }
            }
            catch
            {
                bitmap?.Dispose();
                bitmap = null;
                error = VoxPixPickError.Unreadable;
                return false;
            }
        }

        internal static string VoxPixSafeStem(string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName ?? "");
            var sb = new StringBuilder();
            foreach (char c in stem)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == ' ') sb.Append(c);
                else sb.Append('_');
            }
            string result = sb.ToString().Trim();
            if (result.Length == 0) result = "image";
            if (result.Length > 64) result = result.Substring(0, 64).Trim();
            if (result.Length == 0) result = "image";
            return result;
        }

        private static StringComparison VoxPixPathComparison =>
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

        internal static bool IsVoxPixDirectChild(string path, string folder)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(folder)) return false;
            try
            {
                string fullPath = Path.GetFullPath(path);
                if (string.IsNullOrEmpty(Path.GetFileName(fullPath))) return false;
                string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                string parent = Path.GetDirectoryName(fullPath);
                if (string.IsNullOrEmpty(parent)) return false;
                parent = Path.TrimEndingDirectorySeparator(parent);
                return string.Equals(parent, dir, VoxPixPathComparison);
            }
            catch { return false; }
        }

        private static bool TryReadVoxPixImagesFolder(out string folder)
        {
            try
            {
                folder = GeneratorAssets.FolderPath("images");
                return !string.IsNullOrWhiteSpace(folder);
            }
            catch
            {
                folder = "";
                return false;
            }
        }

        internal static double VoxPixTitleTextWidth(double tileW, double s) =>
            Math.Max(8 * s, tileW - 2 * VoxPixPadUnits * s);

        internal static double VoxPixEmptyIconSize(double s) => VoxPixEmptyIconUnits * s;

        internal static double VoxPixEmptyTextWidth(double tileW, double s) =>
            Math.Max(8 * s, VoxPixTitleTextWidth(tileW, s) - VoxPixEmptyIconSize(s) - VoxPixEmptyGapUnits * s);

        internal static double FitVoxPixText(Context ctx, string text, double maxWidth,
            double maxPx, double minPx, bool mono, FontWeight weight)
        {
            double px = Math.Max(minPx, maxPx);
            while (true)
            {
                if (mono) UiFonts.SelectMono(ctx, weight);
                else UiFonts.Select(ctx, weight);
                ctx.SetFontSize(px);
                if (ctx.TextExtents(text ?? "").Width <= maxWidth || px <= minPx + 0.001) return px;
                px = Math.Max(minPx, px - 0.5);
            }
        }

        private VoxPixSlotVisual EnsureVoxPixSlotVisual(int slot, string path, double tileW, double tileH, double s)
        {
            if (voxPixPickerDisposed || slot < 0 || slot >= VoxPixSlotCount) return null;
            path = path ?? "";
            string key = VoxPixVisualKey(slot, path, tileW, tileH);
            var existing = voxPixSlotVisuals[slot];
            if (existing != null && existing.Key == key) return existing;
            ClearVoxPixSlotVisual(slot);

            var visual = new VoxPixSlotVisual { Key = key };
            try
            {
                if (path.Length > 0 && TryReadVoxPixImagesFolder(out string imagesDir) &&
                    IsVoxPixDirectChild(path, imagesDir))
                {
                    visual.Thumb = StudioCatalogElement.BuildThumbTexture(capi, path, null, 0, 0,
                        (int)VoxPixThumbUnits, (int)VoxPixThumbUnits, s, 2);
                }

                int cw = Math.Max(1, (int)Math.Ceiling(tileW));
                int ch = Math.Max(1, (int)Math.Ceiling(tileH));
                double pad = VoxPixPadUnits * s;
                double thumb = VoxPixThumbUnits * s;
                double innerW = VoxPixTitleTextWidth(tileW, s);
                double topRowY = VoxPixThumbTopUnits * s;
                double titleTop = VoxPixTitleTopUnits * s;
                string title = VoxViewTitle(slot) ?? "";
                string fileLabel = path.Length == 0 ? Lang.T("(empty)") : Path.GetFileName(path);

                using (var surface = new ImageSurface(Format.ARGB32, cw, ch))
                {
                    using (var ctx = new Context(surface))
                    {
                        CatalogGrid.DrawCardChrome(ctx, cw, ch, s, 38, 52, 55);

                        VoxelTheme.SetColor(ctx, 255, 242, 214, 1);
                        FitVoxPixText(ctx, title, innerW, 13 * s, 9 * s, false, FontWeight.Bold);
                        var titleExt = ctx.TextExtents(title);
                        ctx.MoveTo(pad - titleExt.XBearing, titleTop - titleExt.YBearing);
                        ctx.ShowText(title);

                        if (path.Length == 0)
                        {
                            string emptyLabel = Lang.T("(empty)");
                            double iconSize = Math.Min(VoxPixEmptyIconSize(s), thumb * 0.6);
                            double gap = VoxPixEmptyGapUnits * s;
                            double labelMax = Math.Max(8 * s, innerW - iconSize - gap);
                            FitVoxPixText(ctx, emptyLabel, labelMax, 11 * s, 8 * s, true, FontWeight.Normal);
                            var emptyExt = ctx.TextExtents(emptyLabel);
                            double total = iconSize + gap + emptyExt.Width;
                            double groupX = Math.Max(pad, (tileW - total) / 2.0);
                            VoxelIcons.Draw(ctx, "image", groupX + iconSize / 2.0, topRowY + thumb / 2.0,
                                iconSize, 139, 228, 197, 0.75);
                            VoxelTheme.SetColor(ctx, 178, 200, 192, 0.95);
                            ctx.MoveTo(groupX + iconSize + gap - emptyExt.XBearing,
                                topRowY + (thumb - emptyExt.Height) / 2.0 - emptyExt.YBearing);
                            ctx.ShowText(emptyLabel);
                        }
                        else
                        {
                            double textX = pad + thumb + VoxPixTextGapUnits * s;
                            double textW = Math.Max(8 * s, tileW - textX - 4 * s);
                            UiFonts.SelectMono(ctx);
                            ctx.SetFontSize(GuiElement.scaled(11));
                            VoxelTheme.SetColor(ctx, 178, 200, 192, 0.95);
                            string fileFit = SharedUi.FitEllipsis(ctx, fileLabel ?? "", textW);
                            var fileExt = ctx.TextExtents(fileFit);
                            ctx.MoveTo(textX - fileExt.XBearing,
                                topRowY + (thumb - fileExt.Height) / 2.0 - fileExt.YBearing);
                            ctx.ShowText(fileFit);

                            if (visual.Thumb == null || visual.Thumb.TextureId == 0)
                            {
                                VoxelIcons.Draw(ctx, "image", pad + thumb / 2.0, topRowY + thumb / 2.0,
                                    thumb * 0.55, 178, 146, 128, 0.65);
                            }
                        }
                    }
                    surface.Flush();
                    visual.Card = new LoadedTexture(capi);
                    capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref visual.Card);
                }
                if (path.Length > 0) visual.Badge = BuildVoxPixBadgeTexture(s);
                voxPixSlotVisuals[slot] = visual;
                return visual;
            }
            catch
            {
                DisposeVoxPixVisual(visual);
                return null;
            }
        }

        internal static bool VoxPixDrawsClearBadge(string path)
        {
            return !string.IsNullOrWhiteSpace(path);
        }

        internal static bool HitVoxPixGrid(double mouseX, double mouseY, double renderX, double renderY,
            double width, double height, double scale, string[] paths, out int slot, out bool clear)
        {
            slot = -1;
            clear = false;
            double s = scale;
            double lx = mouseX - renderX, ly = mouseY - renderY;
            if (width <= 1 || height <= 1 || lx < 0 || ly < 0 || lx >= width || ly >= height) return false;
            double gap = VoxPixGapUnits * s;
            double tileW = Math.Max(1.0, (width - gap) / 2.0);
            double tileH = VoxPixTileHUnits * s;
            double rowSpan = tileH + gap;
            int row = (int)Math.Floor(ly / rowSpan);
            if (row < 0 || row >= 3) return false;
            double inRow = ly - row * rowSpan;
            if (inRow >= tileH) return false;
            int col;
            if (lx < tileW) col = 0;
            else if (lx >= tileW + gap && lx < tileW + gap + tileW) col = 1;
            else return false;
            double localX = lx - col * (tileW + gap);
            int index = row * 2 + col;
            if (index < 0 || index >= VoxPixSlotCount) return false;
            slot = index;
            string path = paths != null && index < paths.Length ? paths[index] : "";
            if (VoxPixDrawsClearBadge(path))
            {
                double bx = VoxPixBadgeXUnits * s;
                double by = VoxPixBadgeTopUnits * s;
                double bs = VoxPixBadgeUnits * s;
                if (localX >= bx && localX <= bx + bs && inRow >= by && inRow <= by + bs)
                    clear = true;
            }
            return true;
        }

        internal static void VoxPixClearSlotPath(string[] paths, int slot)
        {
            if (paths == null || slot < 0 || slot >= paths.Length) return;
            paths[slot] = "";
        }

        private string VoxPixVisualKey(int slot, string path, double tileW, double tileH)
        {
            string file = "";
            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    var info = new FileInfo(path);
                    file = info.Exists
                        ? info.Length.ToString(CultureInfo.InvariantCulture) + ":" +
                          info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
                        : "missing";
                }
                catch { file = "error"; }
            }
            return slot.ToString(CultureInfo.InvariantCulture) + "|" + (VoxViewTitle(slot) ?? "") + "|" + path + "|" +
                   file + "|" + ((int)Math.Ceiling(tileW)).ToString(CultureInfo.InvariantCulture) + "x" +
                   ((int)Math.Ceiling(tileH)).ToString(CultureInfo.InvariantCulture);
        }

        private LoadedTexture BuildVoxPixBadgeTexture(double s)
        {
            try
            {
                int size = Math.Max(1, (int)Math.Ceiling(VoxPixBadgeUnits * s));
                using (var surface = new ImageSurface(Format.ARGB32, size, size))
                {
                    using (var ctx = new Context(surface))
                    {
                        double c = size / 2.0;
                        ctx.Arc(c, c, Math.Max(1, c - 0.5), 0, Math.PI * 2);
                        VoxelTheme.SetColor(ctx, 74, 38, 40, 0.96);
                        ctx.Fill();
                        VoxelIcons.Draw(ctx, "x", c, c, size * 0.62, 255, 205, 190, 0.95);
                    }
                    surface.Flush();
                    var tex = new LoadedTexture(capi);
                    capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
                    return tex;
                }
            }
            catch { return null; }
        }

        private void ClearVoxPixSlotVisual(int slot)
        {
            if (slot < 0 || slot >= voxPixSlotVisuals.Length) return;
            var visual = voxPixSlotVisuals[slot];
            voxPixSlotVisuals[slot] = null;
            DisposeVoxPixVisual(visual);
        }

        private static void DisposeVoxPixVisual(VoxPixSlotVisual visual)
        {
            if (visual == null) return;
            try { visual.Card?.Dispose(); } catch { }
            try { visual.Thumb?.Dispose(); } catch { }
            try { visual.Badge?.Dispose(); } catch { }
            visual.Card = null;
            visual.Thumb = null;
            visual.Badge = null;
        }

        private sealed class VoxPixSlotsElement : GuiElement
        {
            private readonly ICoreClientAPI capi;
            private readonly ModelBrowserDialog owner;
            private int pressedSlot = -1;
            private bool pressedClear;

            public VoxPixSlotsElement(ICoreClientAPI capi, ModelBrowserDialog owner, ElementBounds bounds)
                : base(capi, bounds)
            {
                this.capi = capi;
                this.owner = owner;
            }

            private static double Sc => GuiElement.scaled(1);

            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
            }

            private bool Hit(double mouseX, double mouseY, out int slot, out bool clear)
            {
                Bounds.CalcWorldBounds();
                return HitVoxPixGrid(mouseX, mouseY, Bounds.renderX, Bounds.renderY,
                    Bounds.OuterWidth, Bounds.OuterHeight, Sc, owner.voxPixPaths, out slot, out clear);
            }

            public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
            {
                if (args.Button == 0 && Hit(args.X, args.Y, out int slot, out bool clear))
                {
                    pressedSlot = slot;
                    pressedClear = clear;
                }
                else
                {
                    pressedSlot = -1;
                    pressedClear = false;
                }
                if (Bounds.PointInside(args.X, args.Y)) args.Handled = true;
            }

            public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
            {
                int pressedS = pressedSlot;
                bool pressedC = pressedClear;
                pressedSlot = -1;
                pressedClear = false;
                if (args.Button == 0 && pressedS >= 0 &&
                    Hit(args.X, args.Y, out int slot, out bool clear) &&
                    slot == pressedS && clear == pressedC)
                {
                    args.Handled = true;
                    if (clear) owner.ClearVoxPixSlot(slot);
                    else owner.OnVoxPixSlotClicked(slot);
                    return;
                }
                base.OnMouseUp(api, args);
            }

            public override void RenderInteractiveElements(float deltaTime)
            {
                Bounds.CalcWorldBounds();
                double s = Sc;
                double rx = Bounds.renderX, ry = Bounds.renderY, w = Bounds.OuterWidth, h = Bounds.OuterHeight;
                if (w <= 1 || h <= 1) return;
                double gap = VoxPixGapUnits * s;
                double tileW = Math.Max(1.0, (w - gap) / 2.0);
                double tileH = VoxPixTileHUnits * s;
                bool hovering = Hit(capi.Input.MouseX, capi.Input.MouseY, out int hoverSlot, out bool hoverClear);
                int openSlot = owner.voxPixPickerSlot;

                for (int slot = 0; slot < VoxPixSlotCount; slot++)
                {
                    int row = slot / 2, col = slot % 2;
                    double x = rx + col * (tileW + gap);
                    double y = ry + row * (tileH + gap);
                    string path = owner.voxPixPaths != null && slot < owner.voxPixPaths.Length
                        ? owner.voxPixPaths[slot] : "";
                    var visual = owner.EnsureVoxPixSlotVisual(slot, path, tileW, tileH, s);
                    if (visual == null || visual.Card == null || visual.Card.TextureId == 0) continue;

                    bool hover = hovering && hoverSlot == slot;
                    bool assigned = VoxPixDrawsClearBadge(path);
                    bool clearActive = hover && hoverClear && assigned;
                    bool pressed = pressedSlot == slot;
                    bool tilePressed = pressed && !pressedClear;
                    bool tileHover = hover && !clearActive;
                    float tint = tilePressed ? 1.08f : (tileHover ? 1.12f : 1f);
                    capi.Render.Render2DTexturePremultipliedAlpha(visual.Card.TextureId,
                        (float)x, (float)y, (float)tileW, (float)tileH, 50f, new Vec4f(tint, tint, tint, 1f));

                    if (visual.Thumb != null && visual.Thumb.TextureId != 0)
                    {
                        double tx = x + VoxPixPadUnits * s;
                        double ty = y + VoxPixThumbTopUnits * s;
                        capi.Render.Render2DTexturePremultipliedAlpha(visual.Thumb.TextureId,
                            (float)tx, (float)ty, (float)(VoxPixThumbUnits * s), (float)(VoxPixThumbUnits * s),
                            50.5f, new Vec4f(tint, tint, tint, 1f));
                    }
                    if (assigned && visual.Badge != null && visual.Badge.TextureId != 0)
                    {
                        double bx = x + VoxPixBadgeXUnits * s;
                        double by = y + VoxPixBadgeTopUnits * s;
                        float badgeTint = (pressed && pressedClear) ? 1.3f : (clearActive ? 1.45f : 1f);
                        capi.Render.Render2DTexturePremultipliedAlpha(visual.Badge.TextureId,
                            (float)bx, (float)by, (float)(VoxPixBadgeUnits * s), (float)(VoxPixBadgeUnits * s),
                            50.7f, new Vec4f(badgeTint, badgeTint, badgeTint, 1f));
                    }

                    if (openSlot == slot)
                    {
                        int bc = VoxelTheme.Argb(119, 211, 178, 255);
                        float bw = (float)(2 * s);
                        VoxelTheme.FillRect(capi, (float)x, (float)y, (float)tileW, bw, bc, 51f);
                        VoxelTheme.FillRect(capi, (float)x, (float)(y + tileH - bw), (float)tileW, bw, bc, 51f);
                        VoxelTheme.FillRect(capi, (float)x, (float)y, bw, (float)tileH, bc, 51f);
                        VoxelTheme.FillRect(capi, (float)(x + tileW - bw), (float)y, bw, (float)tileH, bc, 51f);
                    }
                }
            }
        }
    }
}
