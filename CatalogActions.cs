using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cairo;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using SysPath = System.IO.Path;
using SysIO = System.IO;

namespace AutomaticChiselling
{
    public partial class ModelBrowserDialog
    {
        private const long TitleDoubleClickMs = 450;
        private long lastTitleClickMs = -1;
        private double lastTitleClickX, lastTitleClickY;
        private string lastTitleClickModel;
        private long lastStudioTitleClickMs = -1;
        private double lastStudioTitleClickX, lastStudioTitleClickY;
        private string lastStudioTitleClickKey;
        private static readonly char[] InvalidSourceNameChars = { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };
        internal Func<string> LoadedModelNameProvider;
        internal Action<string, string> OnModelRenamed;

        internal sealed class CatalogConfirmPopup : ModalPopupDialog
        {
            private const int DLG_W = 560;
            private const int DLG_H = 230;

            private readonly string title;
            private readonly string message;
            private readonly string confirmLabel;
            private readonly bool noticeOnly;
            private ElementBounds bgBounds;
            private long openStartMs;
            private bool closingPlayed;
            public Action OnConfirm;
            public Action OnCancel;

            public override string ToggleKeyCombinationCode => null;

            public CatalogConfirmPopup(ICoreClientAPI capi, string title, string message,
                string confirmLabel, bool noticeOnly) : base(capi)
            {
                this.title = title ?? "";
                this.message = message ?? "";
                this.confirmLabel = confirmLabel ?? "";
                this.noticeOnly = noticeOnly;
                openStartMs = capi.ElapsedMilliseconds;
                SetupDialog();
            }

            private void SetupDialog()
            {
                var dialogBounds = ElementStdBounds.AutosizedMainDialog
                    .WithAlignment(EnumDialogArea.CenterMiddle);
                bgBounds = ElementBounds.Fixed(0, 0, DLG_W, DLG_H);
                var messageBounds = ElementBounds.Fixed(22, 48, DLG_W - 44, DLG_H - 112);
                int btnY = DLG_H - 54;

                var compo = capi.Gui.CreateCompo(
                        "autochisel_confirm_" + Guid.NewGuid().ToString("N"), dialogBounds)
                    .AddVoxelChrome(capi, bgBounds, title, true, openStartMs)
                    .AddVoxelCloseButton(capi, bgBounds, () => OnCancelClicked());
                compo.AddStaticCustomDraw(messageBounds, (ctx, s, b) =>
                {
                    if (string.IsNullOrEmpty(message)) return;
                    double sc = GuiElement.scaled(1);
                    UiFonts.Select(ctx, FontWeight.Normal);
                    ctx.SetFontSize(GuiElement.scaled(14.5));
                    VoxelTheme.SetColor(ctx, 226, 216, 196, 0.95);
                    const double lineH = 20;
                    var lines = WrapStudioLines(ctx, message, Math.Max(40, b.InnerWidth - 4 * sc), 5);
                    if (lines.Count == 0) return;
                    double top = b.drawY + Math.Max(0, (b.InnerHeight - lines.Count * lineH * sc) / 2.0);
                    for (int i = 0; i < lines.Count; i++)
                    {
                        var ext = ctx.TextExtents(lines[i]);
                        DrawStudioText(ctx, lines[i], b.drawX + (b.InnerWidth - ext.Width) / 2.0,
                            top + i * lineH * sc);
                    }
                });
                if (noticeOnly)
                {
                    var closeBounds = ElementBounds.Fixed(DLG_W - 132, btnY, 110, 34);
                    compo.AddVoxelButton(capi, confirmLabel, OnConfirmClicked, closeBounds,
                        "btnNoticeClose", VoxelButtonStyle.Primary, 13f);
                }
                else
                {
                    var cancelBounds = ElementBounds.Fixed(DLG_W - 248, btnY, 110, 34);
                    var confirmBounds = ElementBounds.Fixed(DLG_W - 132, btnY, 110, 34);
                    compo.AddVoxelButton(capi, Lang.T("Cancel"), OnCancelClicked, cancelBounds,
                        "btnConfirmCancel", VoxelButtonStyle.Normal, 13f);
                    compo.AddVoxelButton(capi, confirmLabel, OnConfirmClicked, confirmBounds,
                        "btnConfirmOk", VoxelButtonStyle.Primary, 13f);
                }
                SingleComposer = compo.Compose();
            }

            public override void OnKeyDown(KeyEvent args)
            {
                if (args != null && args.KeyCode == (int)GlKeys.Escape)
                {
                    OnCancelClicked();
                    args.Handled = true;
                    return;
                }
                base.OnKeyDown(args);
            }

            public override bool OnEscapePressed()
            {
                if (IsOpened())
                {
                    OnCancelClicked();
                    return true;
                }
                return false;
            }

            private bool OnConfirmClicked()
            {
                if (!noticeOnly) OnConfirm?.Invoke();
                TryClose();
                return true;
            }

            private bool OnCancelClicked()
            {
                if (!noticeOnly) OnCancel?.Invoke();
                TryClose();
                return true;
            }

            public override void OnRenderGUI(float deltaTime)
            {
                VoxelTheme.AnimateComposer(capi, SingleComposer, openStartMs, VoxelTheme.ChromeDurationMs);
                base.OnRenderGUI(deltaTime);
                VoxelTheme.DrawLogo(capi, bgBounds);
                VoxelTheme.DrawRevealMask(capi, bgBounds, openStartMs);
            }

            public override bool TryClose()
            {
                if (!closingPlayed)
                {
                    closingPlayed = true;
                    VoxelFxOverlay.PlayScatter(capi, bgBounds);
                }
                return base.TryClose();
            }

            public override void OnGuiOpened()
            {
                closingPlayed = false;
                openStartMs = capi.ElapsedMilliseconds;
                base.OnGuiOpened();
            }

            public override bool CaptureAllInputs() => true;

            protected override void OnOutsideClick() => OnCancelClicked();
        }

        internal virtual void ShowCatalogConfirm(string title, string message,
            string confirmLabel, Action onConfirm)
        {
            var popup = new CatalogConfirmPopup(capi, title, message, confirmLabel, noticeOnly: false);
            popup.OnConfirm = onConfirm;
            popup.TryOpen();
        }

        internal virtual void ShowCatalogNotice(string title, string message)
        {
            var popup = new CatalogConfirmPopup(capi, title ?? "", message ?? "",
                Lang.T("Close"), noticeOnly: true);
            popup.TryOpen();
        }

        private static string CreateUniqueTrashFolder(string category, string stem)
        {
            string root = SysPath.Combine(ModPaths.Trash, category);
            SysIO.Directory.CreateDirectory(root);
            string safe = SanitizeFilename(stem ?? "");
            string baseName = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + safe;
            string dir = SysPath.Combine(root, baseName);
            for (int i = 2; SysIO.Directory.Exists(dir); i++)
                dir = SysPath.Combine(root, baseName + "-" + i);
            SysIO.Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteEmptyFolder(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir) && SysIO.Directory.Exists(dir) &&
                    SysIO.Directory.GetFileSystemEntries(dir).Length == 0)
                    SysIO.Directory.Delete(dir);
            }
            catch { }
        }

        private static bool IsSafeStem(string stem) =>
            !string.IsNullOrEmpty(stem) &&
            stem != "." && stem != ".." &&
            stem.IndexOfAny(SysIO.Path.GetInvalidFileNameChars()) < 0;

        private bool IsModelLoaded(string stem)
        {
            string loaded;
            try { loaded = LoadedModelNameProvider?.Invoke(); }
            catch { return false; }
            return !string.IsNullOrEmpty(loaded) && !string.IsNullOrEmpty(stem) &&
                string.Equals(loaded, stem, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryReadTextFile(string path, out string content, out string error)
        {
            content = null;
            error = null;
            try
            {
                content = SysIO.File.Exists(path) ? SysIO.File.ReadAllText(path) : null;
                return true;
            }
            catch (Exception e) { error = e.Message; return false; }
        }

        private static void TryDeleteFileQuiet(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && SysIO.File.Exists(path)) SysIO.File.Delete(path);
            }
            catch { }
        }

        private static bool TryStageTextFile(string targetPath, string content,
            out string tempPath, out string error)
        {
            tempPath = null;
            error = null;
            string temp = null;
            try
            {
                string dir = SysPath.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir)) SysIO.Directory.CreateDirectory(dir);
                temp = SysPath.Combine(dir ?? "",
                    "." + SysPath.GetFileName(targetPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
                using (var fs = new SysIO.FileStream(temp, SysIO.FileMode.CreateNew,
                           SysIO.FileAccess.Write, SysIO.FileShare.None))
                using (var writer = new SysIO.StreamWriter(fs, new System.Text.UTF8Encoding(false)))
                {
                    writer.Write(content ?? "");
                    writer.Flush();
                    fs.Flush(true);
                }
                tempPath = temp;
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                if (temp != null) TryDeleteFileQuiet(temp);
                return false;
            }
        }

        private static bool TryCommitStagedFile(string tempPath, string targetPath, out string error)
        {
            error = null;
            try
            {
                SysIO.File.Move(tempPath, targetPath, true);
                return true;
            }
            catch (Exception e) { error = e.Message; return false; }
        }

        private static void TryRestoreTextFile(string targetPath, string originalContent)
        {
            try
            {
                if (originalContent == null) { TryDeleteFileQuiet(targetPath); return; }
                if (!TryStageTextFile(targetPath, originalContent, out string temp, out _)) return;
                if (!TryCommitStagedFile(temp, targetPath, out _)) TryDeleteFileQuiet(temp);
            }
            catch { }
        }

        private static bool TryResolveModelFile(string stem, out string modelPath,
            out string actualStem, out string error)
        {
            modelPath = null;
            actualStem = null;
            error = null;
            if (!IsSafeStem(stem))
            {
                error = Lang.T("The model file was not found.");
                return false;
            }
            string match = null;
            string matchedStem = null;
            int count = 0;
            try
            {
                if (SysIO.Directory.Exists(ModPaths.Models))
                {
                    foreach (var file in SysIO.Directory.GetFiles(ModPaths.Models, "*.vox"))
                    {
                        string fileStem = SysPath.GetFileNameWithoutExtension(file);
                        if (!string.Equals(fileStem, stem, StringComparison.OrdinalIgnoreCase)) continue;
                        count++;
                        match = file;
                        matchedStem = fileStem;
                    }
                }
            }
            catch { count = 0; }
            if (count != 1 || string.IsNullOrEmpty(match) || !SysIO.File.Exists(match))
            {
                error = Lang.T("The model file was not found.");
                return false;
            }
            modelPath = SysPath.GetFullPath(match);
            actualStem = matchedStem;
            return true;
        }

        private static bool ModelStemExists(string stem)
        {
            try
            {
                if (!SysIO.Directory.Exists(ModPaths.Models)) return false;
                foreach (var file in SysIO.Directory.GetFiles(ModPaths.Models, "*.vox"))
                    if (string.Equals(SysPath.GetFileNameWithoutExtension(file), stem,
                            StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            catch { return true; }
        }

        private static string ModelProgressPath(string stem) =>
            SysPath.Combine(ModPaths.Progress, stem + "_progress.json");

        internal static bool TryValidateModelName(string rawName, out string newStem, out string error)
        {
            error = null;
            newStem = (rawName ?? "").Trim();
            if (newStem.EndsWith(".vox", StringComparison.OrdinalIgnoreCase))
                newStem = newStem.Substring(0, newStem.Length - 4).TrimEnd();
            if (newStem.Length == 0)
            {
                error = Lang.T("Model name cannot be empty.");
                return false;
            }
            if (newStem.Length > 100)
            {
                error = Lang.T("The model name is too long.");
                return false;
            }
            if (newStem == "." || newStem == ".." || newStem.EndsWith(".") ||
                newStem.IndexOfAny(SysIO.Path.GetInvalidFileNameChars()) >= 0 ||
                newStem.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 ||
                newStem.Any(char.IsControl))
            {
                error = Lang.T("The model name contains invalid characters.");
                return false;
            }
            return true;
        }

        internal virtual void ShowRenameModelPopup(string initialName)
        {
            var popup = new TextInputPopup(capi, Lang.T("Rename model"), initialName ?? "");
            popup.OnSave = text =>
            {
                if (!TryRenameSelectedModel(text, out string error))
                    ShowCatalogNotice(Lang.T("Could not rename model"), error);
            };
            popup.TryOpen();
        }

        internal virtual void PromptRenameSelectedModel()
        {
            var m = SelectedModel;
            if (m == null) return;
            ShowRenameModelPopup(m.FileName);
        }

        internal bool TryRenameSelectedModel(string rawName, out string error)
        {
            var m = SelectedModel;
            if (m == null)
            {
                error = Lang.T("The model file was not found.");
                return false;
            }
            return TryRenameModel(m.FileName, rawName, out error);
        }

        internal bool TryRenameModel(string oldStem, string rawName, out string error)
        {
            error = null;
            if (!TryValidateModelName(rawName, out string newStem, out error)) return false;
            if (string.IsNullOrEmpty(oldStem)) { error = Lang.T("The model file was not found."); return false; }
            if (string.Equals(newStem, oldStem, StringComparison.OrdinalIgnoreCase)) return true;
            if (!TryResolveModelFile(oldStem, out string modelPath, out string actualOldStem, out error))
                return false;
            if (ModelStemExists(newStem) ||
                SysIO.File.Exists(SysPath.Combine(ModPaths.Models, newStem + ".vox")))
            {
                error = Lang.T("A model with that name already exists.");
                return false;
            }

            string oldProgressPath = ModelProgressPath(actualOldStem);
            string newProgressPath = ModelProgressPath(newStem);
            bool hasProgress = SysIO.File.Exists(oldProgressPath);
            if (SysIO.File.Exists(newProgressPath))
            {
                error = Lang.T("A progress file for that name already exists.");
                return false;
            }
            bool hasMapping = sessionMaterialMappings.ContainsKey(actualOldStem);
            if (sessionMaterialMappings.ContainsKey(newStem))
            {
                error = Lang.T("Material mappings for that name already exist.");
                return false;
            }
            bool hasFavorite = favorites.Contains(actualOldStem);

            string updatedProgress = null;
            if (hasProgress)
            {
                try
                {
                    var progress = JObject.Parse(SysIO.File.ReadAllText(oldProgressPath));
                    progress["ModelFileName"] = newStem;
                    updatedProgress = progress.ToString(Newtonsoft.Json.Formatting.Indented);
                }
                catch (Exception e)
                {
                    error = string.Format(Lang.T("Could not update the progress file: {0}"), e.Message);
                    return false;
                }
            }

            string tempProgress = null, tempMappings = null, tempFavorites = null;
            string originalMappings = null, originalFavorites = null;
            try
            {
                if (hasProgress && !TryStageTextFile(newProgressPath, updatedProgress,
                        out tempProgress, out string stageError))
                {
                    error = string.Format(Lang.T("Could not update the progress file: {0}"), stageError);
                    return false;
                }

                if (hasMapping)
                {
                    if (!TryReadTextFile(ModPaths.MappingsFile, out originalMappings, out string readError))
                    {
                        error = string.Format(Lang.T("Could not update material mappings: {0}"), readError);
                        return false;
                    }
                    var newMappings = new Dictionary<string, MaterialMapping>(sessionMaterialMappings,
                        StringComparer.OrdinalIgnoreCase);
                    sessionMaterialMappings.TryGetValue(actualOldStem, out var mappingToMove);
                    newMappings.Remove(actualOldStem);
                    newMappings[newStem] = mappingToMove;
                    string json = Newtonsoft.Json.JsonConvert.SerializeObject(newMappings,
                        Newtonsoft.Json.Formatting.Indented);
                    if (!TryStageTextFile(ModPaths.MappingsFile, json, out tempMappings, out stageError))
                    {
                        error = string.Format(Lang.T("Could not update material mappings: {0}"), stageError);
                        return false;
                    }
                }

                if (hasFavorite)
                {
                    if (!TryReadTextFile(ModPaths.FavoritesFile, out originalFavorites, out string readError))
                    {
                        error = string.Format(Lang.T("Could not update favorites: {0}"), readError);
                        return false;
                    }
                    var newFavorites = new HashSet<string>(favorites, StringComparer.OrdinalIgnoreCase);
                    newFavorites.Remove(actualOldStem);
                    newFavorites.Add(newStem);
                    var list = newFavorites.Where(n => !string.IsNullOrEmpty(n))
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                    string json = Newtonsoft.Json.JsonConvert.SerializeObject(list,
                        Newtonsoft.Json.Formatting.Indented);
                    if (!TryStageTextFile(ModPaths.FavoritesFile, json, out tempFavorites, out stageError))
                    {
                        error = string.Format(Lang.T("Could not update favorites: {0}"), stageError);
                        return false;
                    }
                }

                string destModelPath = SysPath.Combine(ModPaths.Models, newStem + ".vox");
                try { SysIO.File.Move(modelPath, destModelPath); }
                catch (Exception e)
                {
                    error = string.Format(Lang.T("Could not rename the file: {0}"), e.Message);
                    return false;
                }
                bool modelMoved = true, newProgressCommitted = false;
                bool mappingCommitted = false, favoritesCommitted = false;

                void Rollback()
                {
                    if (favoritesCommitted)
                    {
                        TryRestoreTextFile(ModPaths.FavoritesFile, originalFavorites);
                        favoritesCommitted = false;
                    }
                    if (mappingCommitted)
                    {
                        TryRestoreTextFile(ModPaths.MappingsFile, originalMappings);
                        mappingCommitted = false;
                    }
                    if (newProgressCommitted)
                    {
                        TryDeleteFileQuiet(newProgressPath);
                        newProgressCommitted = false;
                    }
                    if (modelMoved)
                    {
                        try
                        {
                            if (SysIO.File.Exists(destModelPath) && !SysIO.File.Exists(modelPath))
                                SysIO.File.Move(destModelPath, modelPath);
                        }
                        catch { }
                        modelMoved = false;
                    }
                }

                if (tempProgress != null)
                {
                    if (!TryCommitStagedFile(tempProgress, newProgressPath, out string commitError))
                    {
                        Rollback();
                        error = string.Format(Lang.T("Could not update the progress file: {0}"), commitError);
                        return false;
                    }
                    tempProgress = null;
                    newProgressCommitted = true;
                }
                if (tempMappings != null)
                {
                    if (!TryCommitStagedFile(tempMappings, ModPaths.MappingsFile, out string commitError))
                    {
                        Rollback();
                        error = string.Format(Lang.T("Could not update material mappings: {0}"), commitError);
                        return false;
                    }
                    tempMappings = null;
                    mappingCommitted = true;
                }
                if (tempFavorites != null)
                {
                    if (!TryCommitStagedFile(tempFavorites, ModPaths.FavoritesFile, out string commitError))
                    {
                        Rollback();
                        error = string.Format(Lang.T("Could not update favorites: {0}"), commitError);
                        return false;
                    }
                    tempFavorites = null;
                    favoritesCommitted = true;
                }
                if (hasProgress)
                {
                    try { SysIO.File.Delete(oldProgressPath); }
                    catch (Exception deleteError)
                    {
                        Rollback();
                        error = string.Format(Lang.T("Could not update the progress file: {0}"),
                            deleteError.Message);
                        return false;
                    }
                }

                if (hasMapping)
                {
                    sessionMaterialMappings.TryGetValue(actualOldStem, out var moved);
                    sessionMaterialMappings.Remove(actualOldStem);
                    sessionMaterialMappings[newStem] = moved;
                }
                if (hasFavorite)
                {
                    favorites.Remove(actualOldStem);
                    favorites.Add(newStem);
                }
                try { OnModelRenamed?.Invoke(actualOldStem, newStem); } catch { }
            }
            finally
            {
                if (tempProgress != null) TryDeleteFileQuiet(tempProgress);
                if (tempMappings != null) TryDeleteFileQuiet(tempMappings);
                if (tempFavorites != null) TryDeleteFileQuiet(tempFavorites);
            }

            RefreshModelsAfterChange(newStem);
            return true;
        }

        private void RefreshModelsAfterChange(string selectedStem)
        {
            ScanFileList(false);
            selectedModelIndex = -1;
            if (!string.IsNullOrEmpty(selectedStem))
            {
                int restored = models.FindIndex(m =>
                    string.Equals(m.FileName, selectedStem, StringComparison.OrdinalIgnoreCase));
                if (restored >= 0) selectedModelIndex = restored;
            }
            RefreshVisibleModels(false);
            SetupDialog();
        }

        internal virtual void RequestRemoveModel(int modelIndex)
        {
            if (modelIndex < 0 || modelIndex >= models.Count) return;
            string stem = models[modelIndex].FileName;
            if (!TryResolveModelFile(stem, out _, out string actualStem, out string resolveError))
            {
                ShowCatalogNotice(Lang.T("Could not delete model"), resolveError);
                return;
            }
            if (IsModelLoaded(actualStem))
            {
                ShowCatalogNotice(Lang.T("Cannot delete model"),
                    Lang.T("Unload the loaded model before deleting it."));
                return;
            }
            ShowCatalogConfirm(
                Lang.T("Delete model?"),
                string.Format(Lang.T("Move \"{0}\" and its progress to the trash folder (autochisel/trash)? You can restore them by moving the files back."), actualStem),
                Lang.T("Delete"),
                () =>
                {
                    if (!TryDeleteModel(actualStem, out string error))
                        ShowCatalogNotice(Lang.T("Could not delete model"), error);
                });
        }

        internal bool TryDeleteModel(string stem, out string error)
        {
            error = null;
            if (!TryResolveModelFile(stem, out string modelPath, out string actualStem, out error))
                return false;
            if (IsModelLoaded(actualStem))
            {
                error = Lang.T("Unload the loaded model before deleting it.");
                return false;
            }
            string progressPath = ModelProgressPath(actualStem);
            bool hasProgress = SysIO.File.Exists(progressPath);
            string selectedStem = SelectedModel?.FileName;
            string trashDir;
            try { trashDir = CreateUniqueTrashFolder("models", actualStem); }
            catch (Exception e)
            {
                error = string.Format(Lang.T("Could not move the file to the trash folder: {0}"), e.Message);
                return false;
            }
            string trashModel = SysPath.Combine(trashDir, SysPath.GetFileName(modelPath));
            string trashProgress = SysPath.Combine(trashDir, SysPath.GetFileName(progressPath));
            try { SysIO.File.Move(modelPath, trashModel); }
            catch (Exception e)
            {
                TryDeleteEmptyFolder(trashDir);
                error = string.Format(Lang.T("Could not move the file to the trash folder: {0}"), e.Message);
                return false;
            }
            if (hasProgress)
            {
                try { SysIO.File.Move(progressPath, trashProgress); }
                catch (Exception e)
                {
                    try { SysIO.File.Move(trashModel, modelPath); } catch { }
                    TryDeleteEmptyFolder(trashDir);
                    error = string.Format(Lang.T("Could not move the file to the trash folder: {0}"), e.Message);
                    return false;
                }
            }
            string preferred = string.Equals(selectedStem, actualStem, StringComparison.OrdinalIgnoreCase)
                ? null : selectedStem;
            RefreshModelsAfterChange(preferred);
            return true;
        }

        internal virtual void RequestRemoveStudioGenerator(StudioCatalogItem item)
        {
            if (item == null || item.Payload != "generator") return;
            if (item.Index < 0 || item.Index >= generators.Count)
            {
                ShowCatalogNotice(Lang.T("Cannot delete generator"),
                    Lang.T(ScriptLoader.SourceNoFileReason));
                return;
            }
            var gen = generators[item.Index];
            if (gen == null)
            {
                ShowCatalogNotice(Lang.T("Cannot delete generator"),
                    Lang.T(ScriptLoader.SourceNoFileReason));
                return;
            }
            if (!ScriptLoader.TryGetRemovableSource(gen, out string sourcePath, out string reason))
            {
                ShowCatalogNotice(Lang.T("Cannot delete generator"), Lang.T(reason));
                return;
            }
            if (HasOtherGeneratorWithSource(gen, sourcePath))
            {
                ShowCatalogNotice(Lang.T("Cannot delete generator"),
                    Lang.T(ScriptLoader.SourceAmbiguousReason));
                return;
            }
            string displayName = !string.IsNullOrEmpty(gen.Name)
                ? gen.Name : SysPath.GetFileNameWithoutExtension(sourcePath);
            bool isPackage = string.Equals(SysPath.GetExtension(sourcePath), ".zip", StringComparison.OrdinalIgnoreCase);
            string confirmMessage = isPackage
                ? string.Format(Lang.T("Delete \"{0}\" and move its package to the trash folder (autochisel/trash)? You can restore it by moving the file back."), displayName)
                : string.Format(Lang.T("Delete \"{0}\" and move its script to the trash folder (autochisel/trash)? You can restore it by moving the file back."), displayName);
            ShowCatalogConfirm(
                Lang.T("Delete generator?"),
                confirmMessage,
                Lang.T("Delete"),
                () =>
                {
                    if (!TryDeleteGenerator(gen, out string error))
                        ShowCatalogNotice(Lang.T("Could not delete generator"), error);
                });
        }

        private bool HasOtherGeneratorWithSource(IShapeGenerator gen, string sourcePath)
        {
            foreach (var other in generators)
            {
                if (other == null || ReferenceEquals(other, gen)) continue;
                var rec = ScriptLoader.GetUserGeneratorSource(other);
                if (rec != null && !string.IsNullOrEmpty(rec.SourcePath) &&
                    string.Equals(rec.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        internal bool TryDeleteGenerator(IShapeGenerator gen, out string error)
        {
            error = null;
            int index = generators.IndexOf(gen);
            if (index < 0)
            {
                error = Lang.T(ScriptLoader.SourceNoFileReason);
                return false;
            }
            if (!ScriptLoader.TryGetRemovableSource(gen, out string sourcePath, out string reason))
            {
                error = Lang.T(reason);
                return false;
            }
            if (HasOtherGeneratorWithSource(gen, sourcePath))
            {
                error = Lang.T(ScriptLoader.SourceAmbiguousReason);
                return false;
            }
            string sourceFile = SysPath.GetFullPath(sourcePath);
            string sourceName = SysPath.GetFileName(sourceFile);
            string trashDir;
            try
            {
                trashDir = CreateUniqueTrashFolder("generators",
                    SysPath.GetFileNameWithoutExtension(sourceName));
            }
            catch (Exception e)
            {
                error = string.Format(Lang.T("Could not move the file to the trash folder: {0}"), e.Message);
                return false;
            }
            string trashPath = SysPath.Combine(trashDir, sourceName);
            try { SysIO.File.Move(sourceFile, trashPath); }
            catch (Exception e)
            {
                TryDeleteEmptyFolder(trashDir);
                error = string.Format(Lang.T("Could not move the file to the trash folder: {0}"), e.Message);
                return false;
            }
            index = generators.IndexOf(gen);
            if (index >= 0) generators.RemoveAt(index);
            if (selectedGenerator == index)
            {
                selectedGenerator = -1;
                genActionStatus = ""; genActionError = "";
                ResetGeneratorParams();
            }
            else if (selectedGenerator > index)
            {
                selectedGenerator--;
            }
            SetupDialog();
            return true;
        }

        internal virtual void RequestRemoveStudioItem(StudioCatalogItem item)
        {
            if (item == null) return;
            if (item.Payload == "generator") RequestRemoveStudioGenerator(item);
            else if (item.Payload == "pixel") RequestRemovePixelArtSource(item);
            else if (item.Payload == "import") RequestRemoveImportSource(item);
        }

        private static bool IsSupportedSourceExtension(string ext, bool image)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            return image ? GeneratorAssets.IsSupportedImagePath("x" + ext)
                         : MeshImporter.IsSupported("x" + ext);
        }

        internal static bool TryValidateStudioSourceName(string rawName, string currentFileName,
            bool image, out string newFileName, out string error)
        {
            newFileName = null;
            error = null;
            string trimmed = (rawName ?? "").Trim();
            if (trimmed.Length == 0)
            {
                error = Lang.T("File name cannot be empty.");
                return false;
            }
            string currentExt = SysPath.GetExtension(currentFileName ?? "");
            if (string.IsNullOrEmpty(currentExt))
            {
                error = Lang.T(image ? "The image file was not found." : "The mesh file was not found.");
                return false;
            }
            string rawExt = SysPath.GetExtension(trimmed);
            if (!string.IsNullOrEmpty(rawExt) &&
                !string.Equals(rawExt, currentExt, StringComparison.OrdinalIgnoreCase) &&
                IsSupportedSourceExtension(rawExt, image))
            {
                error = Lang.T("The file extension cannot be changed.");
                return false;
            }
            string stem = trimmed;
            if (trimmed.EndsWith(currentExt, StringComparison.OrdinalIgnoreCase))
                stem = trimmed.Substring(0, trimmed.Length - currentExt.Length).TrimEnd();
            if (stem.Length == 0)
            {
                error = Lang.T("File name cannot be empty.");
                return false;
            }
            if (stem.Length > 100)
            {
                error = Lang.T("The file name is too long.");
                return false;
            }
            if (stem == "." || stem == ".." || stem.EndsWith(".") ||
                stem.IndexOfAny(SysIO.Path.GetInvalidFileNameChars()) >= 0 ||
                stem.IndexOfAny(InvalidSourceNameChars) >= 0 ||
                stem.Any(char.IsControl))
            {
                error = Lang.T("The file name contains invalid characters.");
                return false;
            }
            newFileName = stem + currentExt;
            return true;
        }

        private static bool IsDirectSourceFile(string path, string folder)
        {
            try
            {
                string full = SysPath.GetFullPath(path);
                string dir = SysPath.GetFullPath(folder)
                    .TrimEnd(SysPath.DirectorySeparatorChar, SysPath.AltDirectorySeparatorChar);
                string parent = SysPath.GetDirectoryName(full)?
                    .TrimEnd(SysPath.DirectorySeparatorChar, SysPath.AltDirectorySeparatorChar);
                if (!string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) return false;
                if (!SysIO.File.Exists(full)) return false;
                if ((SysIO.File.GetAttributes(full) & SysIO.FileAttributes.ReparsePoint) != 0) return false;
                return true;
            }
            catch { return false; }
        }

        private static bool TryResolvePixelArtSource(string reference, out string fullPath,
            out string fileName, out string error)
        {
            fullPath = null;
            fileName = null;
            error = Lang.T("The image file was not found.");
            if (string.IsNullOrWhiteSpace(reference)) return false;
            string folder = GeneratorAssets.FolderPath("images");
            bool bare = reference.IndexOfAny(new[] { '/', '\\' }) < 0;
            string refName;
            try { refName = bare ? reference : SysPath.GetFileName(reference); }
            catch { return false; }
            if (string.IsNullOrEmpty(refName)) return false;
            string fullRef = null;
            if (!bare)
            {
                try { fullRef = SysPath.GetFullPath(reference); }
                catch { return false; }
            }
            string match = null;
            foreach (string file in GeneratorAssets.ListImagesInFolder(folder))
            {
                if (!string.Equals(SysPath.GetFileName(file), refName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsDirectSourceFile(file, folder)) continue;
                string candidate = SysPath.GetFullPath(file);
                if (!bare && !string.Equals(candidate, fullRef, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null) return false;
                match = candidate;
            }
            if (match == null) return false;
            fullPath = match;
            fileName = SysPath.GetFileName(match);
            error = null;
            return true;
        }

        private static bool TryResolveImportSource(string reference, out string fullPath,
            out string fileName, out string error)
        {
            fullPath = null;
            fileName = null;
            error = Lang.T("The mesh file was not found.");
            if (string.IsNullOrWhiteSpace(reference)) return false;
            string folder = ModPaths.MeshImports;
            bool bare = reference.IndexOfAny(new[] { '/', '\\' }) < 0;
            string refName;
            try { refName = bare ? reference : SysPath.GetFileName(reference); }
            catch { return false; }
            if (string.IsNullOrEmpty(refName)) return false;
            string fullRef = null;
            if (!bare)
            {
                try { fullRef = SysPath.GetFullPath(reference); }
                catch { return false; }
            }
            string match = null;
            foreach (string file in ListImportSourceFiles())
            {
                if (!string.Equals(SysPath.GetFileName(file), refName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsDirectSourceFile(file, folder)) continue;
                string candidate = SysPath.GetFullPath(file);
                if (!bare && !string.Equals(candidate, fullRef, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null) return false;
                match = candidate;
            }
            if (match == null) return false;
            fullPath = match;
            fileName = SysPath.GetFileName(match);
            error = null;
            return true;
        }

        private static bool TryStageStudioFavorites(string path, IEnumerable<string> favorites,
            out string tempPath, out string error)
        {
            tempPath = null;
            error = null;
            var list = (favorites ?? Enumerable.Empty<string>())
                .Where(n => !string.IsNullOrEmpty(n))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            string json = Newtonsoft.Json.JsonConvert.SerializeObject(list,
                Newtonsoft.Json.Formatting.Indented);
            return TryStageTextFile(path, json, out tempPath, out error);
        }

        private static bool SourceTargetExists(string folder, string newName, string oldPath)
        {
            try
            {
                if (!SysIO.Directory.Exists(folder)) return true;
                string target = SysPath.GetFullPath(SysPath.Combine(folder, newName));
                foreach (string entry in SysIO.Directory.GetFileSystemEntries(folder))
                {
                    string full = SysPath.GetFullPath(entry);
                    if (!string.Equals(SysPath.GetFileName(full), newName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(full, oldPath, StringComparison.OrdinalIgnoreCase)) continue;
                    return true;
                }
                if (SysIO.File.Exists(target) &&
                    !string.Equals(target, oldPath, StringComparison.OrdinalIgnoreCase)) return true;
                if (SysIO.Directory.Exists(target) &&
                    !string.Equals(target, oldPath, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { return true; }
            return false;
        }

        private bool TryDeleteStudioSourceFile(bool image, string reference, out string error)
        {
            error = null;
            string sourcePath, fileName;
            bool resolved = image
                ? TryResolvePixelArtSource(reference, out sourcePath, out fileName, out error)
                : TryResolveImportSource(reference, out sourcePath, out fileName, out error);
            if (!resolved) return false;
            string folder = image ? GeneratorAssets.FolderPath("images") : ModPaths.MeshImports;
            if (!IsDirectSourceFile(sourcePath, folder))
            {
                error = Lang.T(image ? "The image file was not found." : "The mesh file was not found.");
                return false;
            }
            bool wasSelected;
            int oldIndex = -1;
            string[] oldOrdered = null;
            List<string> oldImports = null;
            if (image)
            {
                string selectedName = EnsurePixelArtParams().GetString("file", "");
                wasSelected = string.Equals(selectedName, fileName, StringComparison.OrdinalIgnoreCase);
                oldOrdered = GeneratorAssets.ListImages().OrderBy(SysPath.GetFileName).ToArray();
                for (int i = 0; i < oldOrdered.Length; i++)
                {
                    if (string.Equals(SysPath.GetFullPath(oldOrdered[i]), sourcePath, StringComparison.OrdinalIgnoreCase))
                    {
                        oldIndex = i;
                        break;
                    }
                }
            }
            else
            {
                wasSelected = SameImportPath(SelectedImportPathOrNull(), sourcePath);
                oldImports = ListImportSourceFiles();
                for (int i = 0; i < oldImports.Count; i++)
                {
                    if (string.Equals(SysPath.GetFullPath(oldImports[i]), sourcePath, StringComparison.OrdinalIgnoreCase))
                    {
                        oldIndex = i;
                        break;
                    }
                }
            }

            string scope = image ? "pixelart" : "import";
            string favoriteKey = image ? fileName : sourcePath;
            var favoriteSet = GetStudioFavorites(scope);
            bool hasFavorite = favoriteSet.Contains(favoriteKey);
            string favPath = ModPaths.StudioFavoritesFile(scope);
            string originalFavorites = null, tempFavorites = null;
            if (hasFavorite)
            {
                if (!TryReadTextFile(favPath, out originalFavorites, out string readError))
                {
                    error = string.Format(Lang.T("Could not update favorites: {0}"), readError);
                    return false;
                }
                var updated = new HashSet<string>(favoriteSet, StringComparer.OrdinalIgnoreCase);
                updated.Remove(favoriteKey);
                if (!TryStageStudioFavorites(favPath, updated, out tempFavorites, out string stageError))
                {
                    error = string.Format(Lang.T("Could not update favorites: {0}"), stageError);
                    return false;
                }
            }

            string trashDir;
            try
            {
                trashDir = CreateUniqueTrashFolder(image ? "images" : "imports",
                    SysPath.GetFileNameWithoutExtension(fileName));
            }
            catch (Exception e)
            {
                if (tempFavorites != null) TryDeleteFileQuiet(tempFavorites);
                error = string.Format(Lang.T("Could not move the file to the trash folder: {0}"), e.Message);
                return false;
            }
            string trashPath = SysPath.Combine(trashDir, fileName);
            try { SysIO.File.Move(sourcePath, trashPath); }
            catch (Exception e)
            {
                TryDeleteEmptyFolder(trashDir);
                if (tempFavorites != null) TryDeleteFileQuiet(tempFavorites);
                error = string.Format(Lang.T("Could not move the file to the trash folder: {0}"), e.Message);
                return false;
            }
            if (tempFavorites != null)
            {
                if (!TryCommitStagedFile(tempFavorites, favPath, out string commitError))
                {
                    TryDeleteFileQuiet(tempFavorites);
                    try
                    {
                        if (SysIO.File.Exists(trashPath) && !SysIO.File.Exists(sourcePath))
                            SysIO.File.Move(trashPath, sourcePath);
                    }
                    catch { }
                    TryDeleteEmptyFolder(trashDir);
                    TryRestoreTextFile(favPath, originalFavorites);
                    error = string.Format(Lang.T("Could not update favorites: {0}"), commitError);
                    return false;
                }
                tempFavorites = null;
                favoriteSet.Remove(favoriteKey);
            }

            if (image)
            {
                if (wasSelected)
                {
                    var remaining = oldOrdered
                        .Where(p => !string.Equals(SysPath.GetFullPath(p), sourcePath, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    string next = "";
                    if (remaining.Count > 0)
                    {
                        int pick = Math.Min(Math.Max(oldIndex, 0), remaining.Count - 1);
                        next = SysPath.GetFileName(remaining[pick]);
                    }
                    EnsurePixelArtParams()["file"] = next;
                    ResetGeneratorPreviewCacheOwner();
                }
            }
            else
            {
                if (wasSelected)
                {
                    var remaining = oldImports
                        .Where(p => !string.Equals(SysPath.GetFullPath(p), sourcePath, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    string next = null;
                    if (remaining.Count > 0)
                    {
                        int pick = Math.Min(Math.Max(oldIndex, 0), remaining.Count - 1);
                        next = remaining[pick];
                    }
                    importSelectedPath = next ?? "";
                    importSelectedIdx = -1;
                    importPickedMapping = null;
                    importPickedSignature = null;
                    InvalidateImportPreview();
                    importLastBuiltFor = "";
                }
                RescanObjFolder();
            }
            return true;
        }

        internal bool TryDeletePixelArtSource(string nameOrPath, out string error)
        {
            bool ok = TryDeleteStudioSourceFile(true, nameOrPath, out error);
            if (ok) SetupDialog();
            return ok;
        }

        internal bool TryDeleteImportSource(string pathOrName, out string error)
        {
            bool ok = TryDeleteStudioSourceFile(false, pathOrName, out error);
            if (ok) SetupDialog();
            return ok;
        }

        private bool TryRenameStudioSourceFile(bool image, string reference, string rawName, out string error)
        {
            error = null;
            string sourcePath, oldName;
            bool resolved = image
                ? TryResolvePixelArtSource(reference, out sourcePath, out oldName, out error)
                : TryResolveImportSource(reference, out sourcePath, out oldName, out error);
            if (!resolved) return false;
            string folder = image ? GeneratorAssets.FolderPath("images") : ModPaths.MeshImports;
            if (!IsDirectSourceFile(sourcePath, folder))
            {
                error = Lang.T(image ? "The image file was not found." : "The mesh file was not found.");
                return false;
            }
            // Submitting the displayed filename unchanged is always a no-op, even when
            // the existing catalog name has whitespace or an overlong legacy stem.
            if (string.Equals(rawName, oldName, StringComparison.Ordinal)) return true;
            if (!TryValidateStudioSourceName(rawName, oldName, image, out string newName, out error))
                return false;
            if (string.Equals(newName, oldName, StringComparison.OrdinalIgnoreCase)) return true;
            if (SourceTargetExists(folder, newName, sourcePath))
            {
                error = Lang.T("A file with that name already exists.");
                return false;
            }
            string destPath = SysPath.GetFullPath(SysPath.Combine(folder, newName));

            string scope = image ? "pixelart" : "import";
            string oldKey = image ? oldName : sourcePath;
            string newKey = image ? newName : destPath;
            var favoriteSet = GetStudioFavorites(scope);
            bool hasFavorite = favoriteSet.Contains(oldKey);
            string favPath = ModPaths.StudioFavoritesFile(scope);
            string originalFavorites = null, tempFavorites = null;
            if (hasFavorite)
            {
                if (!TryReadTextFile(favPath, out originalFavorites, out string readError))
                {
                    error = string.Format(Lang.T("Could not update favorites: {0}"), readError);
                    return false;
                }
                var updated = new HashSet<string>(favoriteSet, StringComparer.OrdinalIgnoreCase);
                updated.Remove(oldKey);
                updated.Add(newKey);
                if (!TryStageStudioFavorites(favPath, updated, out tempFavorites, out string stageError))
                {
                    error = string.Format(Lang.T("Could not update favorites: {0}"), stageError);
                    return false;
                }
            }

            try { SysIO.File.Move(sourcePath, destPath); }
            catch (Exception e)
            {
                if (tempFavorites != null) TryDeleteFileQuiet(tempFavorites);
                error = string.Format(Lang.T("Could not rename the file: {0}"), e.Message);
                return false;
            }
            if (tempFavorites != null)
            {
                if (!TryCommitStagedFile(tempFavorites, favPath, out string commitError))
                {
                    TryDeleteFileQuiet(tempFavorites);
                    try
                    {
                        if (SysIO.File.Exists(destPath) && !SysIO.File.Exists(sourcePath))
                            SysIO.File.Move(destPath, sourcePath);
                    }
                    catch { }
                    TryRestoreTextFile(favPath, originalFavorites);
                    error = string.Format(Lang.T("Could not update favorites: {0}"), commitError);
                    return false;
                }
                tempFavorites = null;
                favoriteSet.Remove(oldKey);
                favoriteSet.Add(newKey);
            }

            if (image)
            {
                var pstore = EnsurePixelArtParams();
                if (string.Equals(pstore.GetString("file", ""), oldName, StringComparison.OrdinalIgnoreCase))
                {
                    pstore["file"] = newName;
                    ResetGeneratorPreviewCacheOwner();
                }
            }
            else
            {
                bool wasSelected = SameImportPath(SelectedImportPathOrNull(), sourcePath);
                if (wasSelected)
                {
                    importSelectedPath = destPath;
                    importSelectedIdx = -1;
                    if (!string.IsNullOrEmpty(importLastBuiltFor))
                    {
                        importLastBuiltFor =
                            $"{destPath}|{importSettings.Resolution}|{importSettings.FillInterior}|{importSettings.FlipY}|{importSettings.SwapYZ}";
                    }
                }
                RescanObjFolder();
            }
            return true;
        }

        internal bool TryRenamePixelArtSource(string oldNameOrPath, string rawName, out string error)
        {
            bool ok = TryRenameStudioSourceFile(true, oldNameOrPath, rawName, out error);
            if (ok) SetupDialog();
            return ok;
        }

        internal bool TryRenameImportSource(string oldPathOrName, string rawName, out string error)
        {
            bool ok = TryRenameStudioSourceFile(false, oldPathOrName, rawName, out error);
            if (ok) SetupDialog();
            return ok;
        }

        internal virtual void RequestRemovePixelArtSource(StudioCatalogItem item)
        {
            if (item == null || item.Payload != "pixel") return;
            string reference = !string.IsNullOrEmpty(item.SourcePath) ? item.SourcePath : item.Title;
            if (!TryResolvePixelArtSource(reference, out string fullPath, out string fileName, out string error))
            {
                ShowCatalogNotice(Lang.T("Could not delete image"), error);
                return;
            }
            ShowCatalogConfirm(
                Lang.T("Delete image?"),
                string.Format(Lang.T("Delete source file \"{0}\" and move it to the trash folder (autochisel/trash)? You can restore it by moving the file back. Referenced files are left untouched."), fileName),
                Lang.T("Delete"),
                () =>
                {
                    if (!TryDeletePixelArtSource(fullPath, out string deleteError))
                        ShowCatalogNotice(Lang.T("Could not delete image"), deleteError);
                });
        }

        internal virtual void RequestRemoveImportSource(StudioCatalogItem item)
        {
            if (item == null || item.Payload != "import") return;
            string reference = !string.IsNullOrEmpty(item.SourcePath) ? item.SourcePath : item.Title;
            if (!TryResolveImportSource(reference, out string fullPath, out string fileName, out string error))
            {
                ShowCatalogNotice(Lang.T("Could not delete mesh"), error);
                return;
            }
            ShowCatalogConfirm(
                Lang.T("Delete mesh?"),
                string.Format(Lang.T("Delete source file \"{0}\" and move it to the trash folder (autochisel/trash)? You can restore it by moving the file back. Referenced files are left untouched."), fileName),
                Lang.T("Delete"),
                () =>
                {
                    if (!TryDeleteImportSource(fullPath, out string deleteError))
                        ShowCatalogNotice(Lang.T("Could not delete mesh"), deleteError);
                });
        }

        internal virtual void ShowRenameStudioSourcePopup(bool image, string oldReference, string initialName)
        {
            var popup = new TextInputPopup(capi, Lang.T(image ? "Rename image" : "Rename mesh"),
                initialName ?? "");
            popup.OnSave = text =>
            {
                string renameError = null;
                bool ok = image
                    ? TryRenamePixelArtSource(oldReference, text, out renameError)
                    : TryRenameImportSource(oldReference, text, out renameError);
                if (!ok)
                    ShowCatalogNotice(Lang.T(image ? "Could not rename image" : "Could not rename mesh"), renameError);
            };
            popup.TryOpen();
        }

        internal virtual void PromptRenameSelectedStudioSource()
        {
            if (currentTab == TAB_PIXELART)
            {
                string current = EnsurePixelArtParams().GetString("file", "");
                if (!TryResolvePixelArtSource(current, out string fullPath, out string fileName, out string error))
                {
                    ShowCatalogNotice(Lang.T("Could not rename image"), error);
                    return;
                }
                ShowRenameStudioSourcePopup(true, fullPath, fileName);
            }
            else if (currentTab == 2)
            {
                string current = SelectedImportPathOrNull() ?? "";
                if (!TryResolveImportSource(current, out string fullPath, out string fileName, out string error))
                {
                    ShowCatalogNotice(Lang.T("Could not rename mesh"), error);
                    return;
                }
                ShowRenameStudioSourcePopup(false, fullPath, fileName);
            }
        }

        private string SelectedStudioSourceKeyForTitle()
        {
            if (currentTab == TAB_PIXELART)
            {
                string file = EnsurePixelArtParams().GetString("file", "");
                if (string.IsNullOrEmpty(file)) return null;
                return TryResolvePixelArtSource(file, out string full, out _, out _)
                    ? "pixel|" + full : null;
            }
            if (currentTab == 2)
            {
                string path = SelectedImportPathOrNull();
                if (string.IsNullOrEmpty(path)) return null;
                return TryResolveImportSource(path, out string full, out _, out _)
                    ? "import|" + full : null;
            }
            return null;
        }

        internal bool TryHandleStudioStageTitleClick(double x, double y, bool titleHit, long now)
        {
            string clickKey = titleHit ? SelectedStudioSourceKeyForTitle() : null;
            if (!titleHit || clickKey == null)
            {
                lastStudioTitleClickMs = -1;
                lastStudioTitleClickKey = null;
                return false;
            }
            double radius = 8 * GuiElement.scaled(1);
            if (lastStudioTitleClickMs < 0 || lastStudioTitleClickKey == null ||
                !string.Equals(lastStudioTitleClickKey, clickKey, StringComparison.OrdinalIgnoreCase))
                lastStudioTitleClickMs = -1;
            bool doubleClick = lastStudioTitleClickMs >= 0 && now >= lastStudioTitleClickMs &&
                now - lastStudioTitleClickMs <= TitleDoubleClickMs &&
                Math.Abs(x - lastStudioTitleClickX) <= radius &&
                Math.Abs(y - lastStudioTitleClickY) <= radius;
            if (doubleClick)
            {
                lastStudioTitleClickMs = -1;
                lastStudioTitleClickKey = null;
                stageDragging = false;
                importDragging = false;
                genDragging = false;
                PromptRenameSelectedStudioSource();
                return true;
            }
            lastStudioTitleClickMs = now;
            lastStudioTitleClickX = x;
            lastStudioTitleClickY = y;
            lastStudioTitleClickKey = clickKey;
            return true;
        }

        internal bool TryHandleStageTitleClick(double x, double y, bool titleHit, long now)
        {
            if (!titleHit)
            {
                lastTitleClickMs = -1;
                lastTitleClickModel = null;
                return false;
            }
            string clickModel = SelectedModel?.FileName;
            if (string.IsNullOrEmpty(clickModel))
            {
                lastTitleClickMs = -1;
                lastTitleClickModel = null;
                return false;
            }
            double radius = 8 * GuiElement.scaled(1);
            if (lastTitleClickMs < 0 || lastTitleClickModel == null ||
                !string.Equals(lastTitleClickModel, clickModel, StringComparison.OrdinalIgnoreCase))
                lastTitleClickMs = -1;
            bool doubleClick = lastTitleClickMs >= 0 && now >= lastTitleClickMs &&
                now - lastTitleClickMs <= TitleDoubleClickMs &&
                Math.Abs(x - lastTitleClickX) <= radius &&
                Math.Abs(y - lastTitleClickY) <= radius;
            if (doubleClick)
            {
                lastTitleClickMs = -1;
                lastTitleClickModel = null;
                stageDragging = false;
                PromptRenameSelectedModel();
                return true;
            }
            lastTitleClickMs = now;
            lastTitleClickX = x;
            lastTitleClickY = y;
            lastTitleClickModel = clickModel;
            return true;
        }
    }
}
