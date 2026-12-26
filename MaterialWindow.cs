using System;
using System.Collections.Generic;
using System.Linq;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    internal struct MaterialRect
    {
        public double X, Y, W, H;
        public MaterialRect(double x, double y, double w, double h) { X = x; Y = y; W = w; H = h; }
        public double Right => X + W;
        public double Bottom => Y + H;
        public double CenterX => X + W * 0.5;
        public double CenterY => Y + H * 0.5;
        public bool Contains(double x, double y) => x >= X && x <= Right && y >= Y && y <= Bottom;
    }

    internal sealed class MaterialStrings
    {
        public readonly bool Russian;
        public MaterialStrings(bool russian) { Russian = russian; }

        public string Title => Russian ? "Назначение материалов" : "Material Assignment";
        public string FileBlocks(int n) => Russian ? $"{n} бл." : $"{n} blk.";
        public string AutoPick => Russian ? "Автоподбор" : "Auto-pick";
        public string FromInventory => Russian ? "Из инвентаря" : "From inventory";
        public string FromAllBlocks => Russian ? "Все блоки" : "All blocks";
        public string Assigned(int count, int total) => Russian ? $"Назначено {count} из {total}" : $"Assigned {count} of {total}";
        public string ColorHeading => Russian ? "Цвет модели" : "Model color";
        public string BlockHeading => Russian ? "Игровой блок" : "Game block";
        public string NeedHeading => Russian ? "Нужно" : "Need";
        public string ColorNumber(int n) => Russian ? $"Цвет {n}" : $"Color {n}";
        public string PickBlock => Russian ? "Выбрать блок" : "Pick block";
        public string ClearAssignment => Russian ? "Снять назначение" : "Clear assignment";
        public string BlockFor(string hex) => Russian ? $"Блок для {hex}" : $"Block for {hex}";
        public string SearchPlaceholder => Russian ? "Поиск по названию или коду блока" : "Search block name or code";
        public string Guide => Russian ? "Справка" : "Guide";
        public string InStock(int n) => Russian ? $"В наличии · {n}" : $"In stock · {n}";
        public string NotInStock => Russian ? "Нет в инвентаре" : "Not in inventory";
        public string NothingFound => Russian ? "Ничего не найдено" : "Nothing found";
        public string Preview => Russian ? "Предпросмотр" : "Preview";
        public string RotateMouse => Russian ? "Вращать мышью" : "Drag to rotate";
        public string Compare(string name) => Russian ? $"Примерка · {name}" : $"Try-on · {name}";
        public string Needs => Russian ? "Потребуется" : "Required";
        public string MaterialsUnit(int total) => Russian ? $"· {total} ед. материалов" : $"· {total} mats";
        public string NeedHave => Russian ? "Нужно / в наличии" : "Need / in stock";
        public string PickMaterials => Russian ? "Выбери материалы" : "Pick materials";
        public string Reset => Russian ? "Сбросить" : "Reset";
        public string Back => Russian ? "Назад" : "Back";
        public string Cancel => Russian ? "Отмена" : "Cancel";
        public string Apply => Russian ? "Применить" : "Apply";
        public string NoteIncomplete => Russian ? "Выбери блок для каждого цвета" : "Pick a block for every color";
        public string NoteLack(int lack) => Russian ? $"Не хватает материалов · {lack} шт." : $"Not enough materials · {lack} pcs";
        public string NoteAllAvailable => Russian ? "Все материалы в наличии" : "All materials in stock";
    }

    internal sealed class MaterialChoice
    {
        public string Code;
        public string Name;
        public Block Block;
        public int Have;
        public override string ToString() => Name + " (" + Code + ")";
    }

    internal sealed class MaterialSupplyEntry
    {
        public string Code;
        public string Name;
        public int Need;
        public int Have;
        public byte[] Color;
    }

    internal struct MaterialBindingColumns
    {
        public MaterialRect Color, Pick, Qty, Clear;
        public MaterialRect Swatch, Hex, ColorLabel, Cube, Arrow, QtyText, ClearButton;
    }

    internal sealed class MaterialWindowLayout
    {
        public const double W = 1010, H = 698;
        public const double ContentX = 22, ContentW = 966;
        public const double RowGap = 6, MinRowHeight = 57, ChoiceGap = 6, ChoiceHeight = 56;
        public const double RowScrollStep = 48, ChoiceScrollStep = 124;
        public const double MinTableW = 302, SplitterGap = 14, CompactTableW = 430;
        public const double MaxTableW = (ContentW - SplitterGap) / 2;
        public const double DefaultTableW = MaxTableW;
        public const double SupplyItemW = 176, SupplyGap = 12, SupplyRowH = 38;
        public const double SupplyArrowW = 24, SupplyArrowH = 30;
        public const double EmbeddedW = 978, EmbeddedH = 594;
        public const double EmbeddedContentX = 18, EmbeddedContentW = 942;
        public const double EmbeddedMaxTableW = (EmbeddedContentW - SplitterGap) / 2;

        public bool Embedded;
        public double PageW = W, PageH = H, InsetX = ContentX, InsetW = ContentW;
        public MaterialRect BackButton = new MaterialRect(0, 0, 0, 0);

        public MaterialRect Window = new MaterialRect(0, 0, W, H);
        public MaterialRect Header = new MaterialRect(ContentX, 4, ContentW, 68);
        public MaterialRect Logo = new MaterialRect(ContentX, 10.5, 53, 53);
        public MaterialRect CloseButton = new MaterialRect(945, 16.5, 37, 37);
        public MaterialRect Toolbar = new MaterialRect(ContentX, 72, ContentW, 58);
        public MaterialRect AutoInvButton, AutoAllButton, StatusText, GuideButton;
        public MaterialRect Table = new MaterialRect(ContentX, 140, 543, 369);
        public MaterialRect Preview = new MaterialRect(579, 140, 409, 369);
        public MaterialRect Splitter;
        public bool Compact;
        public MaterialRect PreviewInner = new MaterialRect(581, 142, 405, 365);
        public MaterialRect PreviewSquare = new MaterialRect(601, 142, 365, 365);
        public MaterialRect AutoSpinButton = new MaterialRect(906, 150, 34, 34);
        public MaterialRect HomeButton = new MaterialRect(944, 150, 34, 34);
        public MaterialRect ZoomPlus = new MaterialRect(942, 465, 34, 34);
        public MaterialRect ZoomMag = new MaterialRect(892, 465, 50, 34);
        public MaterialRect ZoomMinus = new MaterialRect(858, 465, 34, 34);
        public MaterialRect RulerButton;
        public MaterialRect MouseHint = new MaterialRect(591, 465, 240, 34);
        public MaterialRect Needs = new MaterialRect(ContentX, 521, ContentW, 100);
        public MaterialRect Footer = new MaterialRect(ContentX, 621, ContentW, 65);
        public MaterialRect ApplyButton, Note;
        public MaterialRect Popup, PopupInner, PopupClose, PopupSearch, PopupFavButton, PopupSortButton, Choices, EmptyChoices;
        public MaterialRect SupplyViewport, SupplyLeftButton, SupplyRightButton, SupplyScrollbar;
        public double MaxSupplyScroll, SupplyScrollStep;
        public bool SupplyOverflow;

        public double RowHeight, RowContentH, MaxRowScroll, ChoiceContentH, MaxChoiceScroll, ChoiceColW;
        public int VisibleRows;
        public bool RowOverflow, ChoiceOverflow;
        public MaterialRect RowViewport, RowScrollbar, ChoiceScrollbar;
        public MaterialStrings Strings;
        public List<MaterialSupplyEntry> Supplies;

        public static double Measure(string text, double size, bool bold, bool mono = false)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            try
            {
                using var surface = new ImageSurface(Format.ARGB32, 1, 1);
                using var ctx = new Context(surface);
                UiFonts.Select(ctx, mono, bold ? FontWeight.Bold : FontWeight.Normal);
                ctx.SetFontSize(size);
                return ctx.TextExtents(text).Width;
            }
            catch { return text.Length * size * (mono ? 0.6 : 0.56); }
        }

        public static MaterialWindowLayout Compute(MaterialStrings strings, int rowCount,
            int assignedCount, int choiceCount, List<MaterialSupplyEntry> supplies,
            double tableWidth = DefaultTableW, bool embedded = false, int visibleRowCount = -1)
        {
            int totalRows = rowCount;
            int visibleRows = visibleRowCount < 0 ? rowCount : visibleRowCount;
            var l = new MaterialWindowLayout { Strings = strings, Supplies = supplies, Embedded = embedded };
            l.PageW = embedded ? EmbeddedW : W;
            l.PageH = embedded ? EmbeddedH : H;
            l.InsetX = embedded ? EmbeddedContentX : ContentX;
            l.InsetW = embedded ? EmbeddedContentW : ContentW;
            l.Window = new MaterialRect(0, 0, l.PageW, l.PageH);

            double maxTableW = embedded ? EmbeddedMaxTableW : MaxTableW;
            double tableW = Math.Clamp(tableWidth, MinTableW, maxTableW);
            l.Compact = tableW < CompactTableW;
            double headerH = embedded ? 32 : 68;
            l.Header = new MaterialRect(l.InsetX, embedded ? 0 : 4, l.InsetW, headerH);
            if (!embedded)
            {
                l.Logo = new MaterialRect(ContentX, 10.5, 53, 53);
                // Header close button sits against the padded right edge.
                l.CloseButton = new MaterialRect(l.Header.Right - 6 - 37, 4 + 2 + (66 - 37) * 0.5, 37, 37);
            }
            else
            {
                l.Logo = new MaterialRect(0, 0, 0, 0);
                l.CloseButton = new MaterialRect(0, 0, 0, 0);
                double backW = Math.Max(72, 28 + 9 + 4 + Measure(strings.Back, 13, true) + 12);
                l.BackButton = new MaterialRect(l.InsetX, 3, backW, 26);
            }

            double toolbarH = embedded ? 44 : 58;
            l.Toolbar = new MaterialRect(l.InsetX, embedded ? 38 : 72, l.InsetW, toolbarH);
            double mainY = embedded ? 90 : 140;
            double mainH = embedded ? 336 : 369;
            l.Table = new MaterialRect(l.InsetX, mainY, tableW, mainH);
            l.Splitter = new MaterialRect(l.Table.Right, l.Table.Y, SplitterGap, l.Table.H);
            double previewX = l.Table.Right + SplitterGap;
            double previewW = l.InsetW - tableW - SplitterGap;
            l.Preview = new MaterialRect(previewX, mainY, previewW, mainH);
            l.PreviewInner = new MaterialRect(l.Preview.X + 2, l.Preview.Y + 2, l.Preview.W - 4, l.Preview.H - 4);
            double square = Math.Min(mainH - 4, Math.Max(120, Math.Min(l.PreviewInner.W, l.PreviewInner.H)));
            l.PreviewSquare = new MaterialRect(
                l.PreviewInner.X + (l.PreviewInner.W - square) * 0.5,
                l.PreviewInner.Y + (l.PreviewInner.H - square) * 0.5, square, square);
            var controls = PreviewControlsLayout.ForStage(
                l.Preview.X, l.Preview.Y, l.Preview.W, l.Preview.H,
                rightMargin: 10, topMargin: 10, bottomMargin: 10,
                toolWidth: 34, toolHeight: 34, toolGap: 4, toolCount: 2,
                zoomRightMargin: 12, zoomButtonWidth: 34, zoomGap: 0,
                zoomLabelWidth: 50, zoomHeight: 34);
            l.AutoSpinButton = new MaterialRect(controls.ToolX(0), controls.ToolsY,
                controls.ToolWidth, controls.ToolHeight);
            l.HomeButton = new MaterialRect(controls.ToolX(1), controls.ToolsY,
                controls.ToolWidth, controls.ToolHeight);
            l.ZoomMinus = new MaterialRect(controls.MinusX, controls.ZoomY,
                controls.ZoomButtonWidth, controls.ZoomHeight);
            l.ZoomMag = new MaterialRect(controls.LabelX, controls.ZoomY,
                controls.LabelW, controls.ZoomHeight);
            l.ZoomPlus = new MaterialRect(controls.PlusX, controls.ZoomY,
                controls.ZoomButtonWidth, controls.ZoomHeight);
            l.RulerButton = new MaterialRect(controls.MinusX - 8 - controls.ZoomButtonWidth,
                controls.ZoomY + 0.5, controls.ZoomButtonWidth, 33);
            double hintX = l.Preview.X + 12;
            double hintW = Math.Max(70, l.RulerButton.X - 8 - hintX);
            double rotateW = Measure(strings.RotateMouse, 14, false);
            hintW = Math.Min(hintW, Math.Max(90, 26 + 8 + rotateW + 10));
            l.MouseHint = new MaterialRect(hintX, controls.ZoomY, hintW, controls.ZoomHeight);

            double startX = l.Toolbar.X + 14;
            double strongW = Measure(strings.AutoPick, 16, true);
            double btnH = embedded ? 32 : 36;
            double btnY = l.Toolbar.Y + (l.Toolbar.H - btnH) * 0.5;
            double invW = 26 + 20 + 9 + Measure(strings.FromInventory, 15, true);
            double allW = 26 + 20 + 9 + Measure(strings.FromAllBlocks, 15, true);
            l.AutoInvButton = new MaterialRect(startX + strongW + 9, btnY, invW, btnH);
            l.AutoAllButton = new MaterialRect(l.AutoInvButton.Right + 9, btnY, allW, btnH);

            double statusW = Measure(strings.Assigned(assignedCount, totalRows), 14, false) + 8 + 18;
            l.StatusText = new MaterialRect(l.Toolbar.Right - 14 - statusW, l.Toolbar.Y, statusW, l.Toolbar.H);

            // Binding rows fill the body like the mockup, then scroll once rows get short.
            const double bodyTop = 36;
            l.RowViewport = new MaterialRect(l.Table.X, l.Table.Y + bodyTop, l.Table.W, l.Table.H - bodyTop);
            double minRowH = l.Compact ? 92 : MinRowHeight;
            if (visibleRows <= 0)
            {
                l.RowHeight = l.Compact ? 92 : 80;
                l.RowContentH = 0;
                l.RowOverflow = false;
            }
            else
            {
                double fit = (l.RowViewport.H - RowGap * (visibleRows - 1)) / visibleRows;
                l.RowHeight = visibleRows <= 5 ? Math.Max(minRowH, fit) : minRowH;
                l.RowContentH = visibleRows * l.RowHeight + RowGap * (visibleRows - 1);
                l.RowOverflow = l.RowContentH > l.RowViewport.H + 0.01;
            }
            l.MaxRowScroll = Math.Max(0, l.RowContentH - l.RowViewport.H);
            l.VisibleRows = Math.Max(1, (int)Math.Floor((l.RowViewport.H + RowGap) / (l.RowHeight + RowGap)));
            if (l.RowOverflow)
                l.RowScrollbar = new MaterialRect(l.Table.Right - 10, l.RowViewport.Y, 8, l.RowViewport.H);

            // Popup covers the whole assign column.
            l.Popup = l.Table;
            l.PopupInner = new MaterialRect(l.Popup.X + 14, l.Popup.Y + 14,
                l.Popup.W - 28, l.Popup.H - 28);
            l.PopupClose = new MaterialRect(l.PopupInner.Right - 34, l.PopupInner.Y + 2, 34, 34);
            double popupFilterY = l.PopupInner.Y + 38 + 10;
            l.PopupSortButton = new MaterialRect(l.PopupInner.Right - 30, popupFilterY, 30, 38);
            l.PopupFavButton = new MaterialRect(l.PopupSortButton.X - 4 - 30, popupFilterY, 30, 38);
            double searchW = Math.Max(40, l.PopupFavButton.X - 6 - l.PopupInner.X);
            l.PopupSearch = new MaterialRect(l.PopupInner.X, popupFilterY, searchW, 38);
            double choicesTop = l.PopupSearch.Bottom + 10;
            double choicesH = Math.Min(251, l.Popup.Bottom - 2 - choicesTop);
            l.Choices = new MaterialRect(l.PopupInner.X, choicesTop, l.PopupInner.W, choicesH);
            int choiceRows = (Math.Max(0, choiceCount) + 1) / 2;
            l.ChoiceContentH = choiceRows > 0 ? choiceRows * ChoiceHeight + (choiceRows - 1) * ChoiceGap : 0;
            l.ChoiceOverflow = l.ChoiceContentH > l.Choices.H + 0.01;
            l.MaxChoiceScroll = Math.Max(0, l.ChoiceContentH - l.Choices.H);
            l.ChoiceColW = (l.Choices.W - (l.ChoiceOverflow ? 10 : 0) - ChoiceGap) * 0.5;
            if (l.ChoiceOverflow)
                l.ChoiceScrollbar = new MaterialRect(l.Choices.Right - 8, l.Choices.Y, 8, l.Choices.H);
            l.EmptyChoices = new MaterialRect(l.Choices.X, l.Choices.Y, l.Choices.W, 24);

            double needsH = embedded ? 90 : 100;
            double footerH = embedded ? 46 : 65;
            l.Needs = new MaterialRect(l.InsetX, embedded ? 434 : 521, l.InsetW, needsH);
            l.Footer = new MaterialRect(l.InsetX, embedded ? 532 : 621, l.InsetW, footerH);

            // Footer: Guide on the left, Apply on the right; the note sits between them.
            double footY = l.Footer.Y + (l.Footer.H - 43) * 0.5;
            double applyW = 44 + 20 + 9 + Measure(strings.Apply, 18, true);
            l.ApplyButton = new MaterialRect(l.Footer.Right - applyW, footY, applyW, 43);
            // Embedded tabs anchor Guide at page x=0; standalone keeps the content inset.
            double guideX = embedded ? 0 : l.Footer.X;
            l.GuideButton = new MaterialRect(guideX, footY, 170, 43);
            double noteX = l.GuideButton.Right + 9;
            l.Note = new MaterialRect(noteX, l.Footer.Y, Math.Max(0, Math.Min(430, l.ApplyButton.X - 9 - noteX)), l.Footer.H);

            // Bottom materials carousel: fixed readable tiles, arrows/scrollbar only on overflow.
            double needInnerX = l.Needs.X + 15, needInnerW = l.Needs.W - 30;
            double supplyY = l.Needs.Y + 2 + 10 + 19 + 11;
            int supplyCount = supplies?.Count ?? 0;
            double supplyContentW = supplyCount > 0
                ? supplyCount * SupplyItemW + (supplyCount - 1) * SupplyGap : 0;
            l.SupplyOverflow = supplyContentW > needInnerW + 0.01;
            double vpX = needInnerX, vpW = needInnerW;
            if (l.SupplyOverflow)
            {
                l.SupplyLeftButton = new MaterialRect(needInnerX,
                    supplyY + (SupplyRowH - SupplyArrowH) * 0.5, SupplyArrowW, SupplyArrowH);
                l.SupplyRightButton = new MaterialRect(needInnerX + needInnerW - SupplyArrowW,
                    supplyY + (SupplyRowH - SupplyArrowH) * 0.5, SupplyArrowW, SupplyArrowH);
                vpX = needInnerX + SupplyArrowW + 8;
                vpW = needInnerW - (SupplyArrowW + 8) * 2;
                l.SupplyScrollbar = new MaterialRect(vpX, l.Needs.Bottom - 8, vpW, 4);
            }
            l.SupplyViewport = new MaterialRect(vpX, supplyY - 2, vpW, SupplyRowH + 4);
            l.MaxSupplyScroll = Math.Max(0, supplyContentW - vpW);
            l.SupplyScrollStep = SupplyItemW + SupplyGap;
            return l;
        }

        public MaterialRect BindingRect(int index, double scroll)
        {
            double reserve = RowOverflow ? 12 : 0;
            return new MaterialRect(Table.X, RowViewport.Y + index * (RowHeight + RowGap) - scroll,
                Table.W - reserve, RowHeight);
        }

        public static MaterialBindingColumns BindingColumns(MaterialRect b)
        {
            var c = new MaterialBindingColumns();
            if (b.H >= 84 && b.W < CompactTableW - 2)
            {
                // Compact two-line row keeps every control reachable on narrow tables.
                double pad = 8;
                c.ClearButton = new MaterialRect(b.Right - pad - 30, b.Y + 8, 30, 30);
                c.QtyText = new MaterialRect(c.ClearButton.X - 4 - 38, b.Y + 6, 38, 22);
                c.Swatch = new MaterialRect(b.X + pad, b.Y + 8, 30, 30);
                double hexX = c.Swatch.Right + 6;
                double hexW = Math.Max(16, c.QtyText.X - 6 - hexX);
                c.Hex = new MaterialRect(hexX, b.Y + 4, hexW, 19);
                c.ColorLabel = new MaterialRect(hexX, c.Hex.Bottom + 1, hexW, 15);
                double pickY = b.Y + 44;
                double compactPickH = Math.Max(34, b.Bottom - 8 - pickY);
                c.Pick = new MaterialRect(b.X + pad, pickY, b.W - pad * 2, compactPickH);
                c.Cube = new MaterialRect(c.Pick.X + 7, c.Pick.CenterY - 14, 26, 28);
                c.Arrow = new MaterialRect(c.Pick.Right - 6 - 16, c.Pick.CenterY - 8, 12, 16);
                c.Color = new MaterialRect(b.X + pad, b.Y, Math.Max(10, c.Swatch.W), b.H);
                c.Qty = new MaterialRect(c.QtyText.X, b.Y, c.QtyText.W, b.H);
                c.Clear = new MaterialRect(c.ClearButton.X, b.Y, c.ClearButton.W, b.H);
                return c;
            }
            double innerX = b.X + 2 + 10;
            double innerW = b.W - 24;
            double colorW = innerW >= 480 ? 147 : Math.Max(78, Math.Min(147, innerW * 0.34));
            bool narrow = innerW < 360;
            double qtyW = innerW >= 420 ? 54 : (narrow ? 34 : 40);
            double clearW = narrow ? 30 : 34;
            double gap = innerW >= 420 ? 8 : (narrow ? 4 : 6);
            double col2 = Math.Max(56, innerW - colorW - qtyW - clearW - gap * 3);
            c.Color = new MaterialRect(innerX, b.Y, colorW, b.H);
            c.Pick = new MaterialRect(c.Color.Right + gap, b.Y, col2, b.H);
            c.Qty = new MaterialRect(c.Pick.Right + gap, b.Y, qtyW, b.H);
            c.Clear = new MaterialRect(c.Qty.Right + gap, b.Y, clearW, b.H);
            bool smallSwatch = colorW < 110;
            double sw = smallSwatch ? 28 : 38;
            double swatchPad = smallSwatch ? 2 : 0;
            c.Swatch = new MaterialRect(c.Color.X + swatchPad, b.CenterY - sw * 0.5, sw, sw);
            double hexGap = smallSwatch ? 6 : 9;
            c.Hex = new MaterialRect(c.Swatch.Right + hexGap, c.Swatch.Y + (smallSwatch ? 1 : 2),
                Math.Max(10, c.Color.Right - c.Swatch.Right - hexGap), 19);
            c.ColorLabel = new MaterialRect(c.Hex.X, c.Hex.Bottom + 2, c.Hex.W, 15);
            double pickH = Math.Min(49, Math.Max(30, b.H - 8));
            var pick = new MaterialRect(c.Pick.X, b.CenterY - pickH * 0.5, c.Pick.W, pickH);
            c.Pick = pick;
            bool narrowPick = pick.W < 96;
            double cubeW = narrowPick ? 24 : 32, cubeH = narrowPick ? 28 : 36;
            double cubePad = narrowPick ? 5 : 9;
            c.Cube = new MaterialRect(pick.X + cubePad, pick.CenterY - cubeH * 0.5, cubeW, cubeH);
            double arrowW = narrowPick ? 12 : 16;
            c.Arrow = new MaterialRect(pick.Right - (narrowPick ? 5 : 9) - arrowW, pick.CenterY - 8, arrowW, 16);
            double clearSize = Math.Min(34, clearW);
            c.ClearButton = new MaterialRect(c.Clear.X + (clearW - clearSize) * 0.5,
                b.CenterY - clearSize * 0.5, clearSize, clearSize);
            c.QtyText = new MaterialRect(c.Qty.X, b.CenterY - 12, qtyW, 24);
            return c;
        }

        public static MaterialRect ChoiceStarRect(MaterialRect choice)
        {
            const double size = 28;
            return new MaterialRect(choice.Right - 4 - size, choice.CenterY - size * 0.5, size, size);
        }

        public MaterialRect ChoiceRect(int index, double scroll)
        {
            int row = index / 2, col = index % 2;
            return new MaterialRect(Choices.X + col * (ChoiceColW + ChoiceGap),
                Choices.Y + row * (ChoiceHeight + ChoiceGap) - scroll, ChoiceColW, ChoiceHeight);
        }

        public static MaterialRect Thumb(MaterialRect track, double scroll, double maxScroll,
            double contentH, double viewportH)
        {
            double minThumb = Math.Min(24, track.H);
            double thumbH = contentH > 0 ? Math.Max(minThumb, track.H * (viewportH / contentH)) : track.H;
            thumbH = Math.Min(track.H, thumbH);
            double top = track.Y;
            if (maxScroll > 0.0001)
                top += (track.H - thumbH) * Math.Clamp(scroll / maxScroll, 0, 1);
            return new MaterialRect(track.X, top, track.W, thumbH);
        }

        public static MaterialRect HorizontalThumb(MaterialRect track, double scroll, double maxScroll,
            double contentW, double viewportW)
        {
            double minThumb = Math.Min(24, track.W);
            double thumbW = contentW > 0 ? Math.Max(minThumb, track.W * (viewportW / contentW)) : track.W;
            thumbW = Math.Min(track.W, thumbW);
            double left = track.X;
            if (maxScroll > 0.0001)
                left += (track.W - thumbW) * Math.Clamp(scroll / maxScroll, 0, 1);
            return new MaterialRect(left, track.Y, thumbW, track.H);
        }

        public bool HitRow(int index, double x, double y, double scroll)
        {
            if (index < 0) return false;
            if (x < RowViewport.X || x > RowViewport.Right || y < RowViewport.Y || y > RowViewport.Bottom) return false;
            if (RowOverflow && RowScrollbar.Contains(x, y)) return false;
            return BindingRect(index, scroll).Contains(x, y);
        }

        public int HitChoice(int count, double x, double y, double scroll)
        {
            if (count <= 0 || !Choices.Contains(x, y)) return -1;
            if (ChoiceOverflow && ChoiceScrollbar.Contains(x, y)) return -1;
            int col = x <= Choices.X + ChoiceColW ? 0 : 1;
            if (col == 1 && x < Choices.X + ChoiceColW + ChoiceGap) return -1;
            double relY = y - Choices.Y + scroll;
            if (relY < 0) return -1;
            double rowPitch = ChoiceHeight + ChoiceGap;
            int row = (int)Math.Floor(relY / rowPitch);
            double within = relY - row * rowPitch;
            if (within > ChoiceHeight) return -1;
            int idx = row * 2 + col;
            return idx >= 0 && idx < count ? idx : -1;
        }
    }

    internal sealed class MaterialWindowController : IDisposable
    {
        private readonly struct BlockRef : IEquatable<BlockRef>
        {
            public readonly int X, Y, Z;
            public BlockRef(int x, int y, int z) { X = x; Y = y; Z = z; }
            public bool Equals(BlockRef other) => X == other.X && Y == other.Y && Z == other.Z;
            public override bool Equals(object obj) => obj is BlockRef o && Equals(o);
            public override int GetHashCode() => (X * 73856093) ^ (Y * 19349663) ^ (Z * 83492791);
        }

        public readonly ICoreClientAPI Capi;
        public readonly string ModelName;
        public readonly MaterialStrings Strings;
        public readonly List<byte> UsedIndices;
        public readonly byte[][] Palette;
        public readonly VoxelsStorage Storage;
        public readonly MaterialMapping EntryMapping;
        public readonly string[] EntryCodes;
        public readonly string[] DraftCodes;
        public readonly Dictionary<byte, int> ColorBlockCounts = new Dictionary<byte, int>();
        public readonly Dictionary<string, int> InventoryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public readonly List<MaterialChoice> Choices = new List<MaterialChoice>();

        private readonly Dictionary<byte, HashSet<BlockRef>> colorAreas = new Dictionary<byte, HashSet<BlockRef>>();
        private readonly Dictionary<string, byte[]> colorCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private readonly Action<MaterialMapping> onApply;
        private readonly Action onClose;
        private readonly Action onLoadRequested;
        private readonly Action onBack;
        private readonly Action onSearchVisibilityChanged;
        private bool searchOpenNotified;
        private MaterialWindowLayout lastLayout;

        public readonly PaneSplitterState PaneSplitter;
        public readonly StageViewState StageView;
        public readonly CatalogFilterState BlockFilter = new CatalogFilterState();
        private HashSet<string> blockFavorites;
        internal GuiComposer BlockSearchComposer;
        public Action OnGuideRequested { get; set; }
        public bool Embedded => onBack != null;
        public bool SearchOpen => EditRow >= 0;
        public bool BlockSearchFocused { get; private set; }
        public MaterialRect PopupSearchRect
        {
            get { if (lastLayout == null) ComputeLayout(); return lastLayout.PopupSearch; }
        }
        public double TableWidth => PaneSplitter.LeftWidth;
        public string Source;
        public int EditRow = -1;
        public string TrialCode;
        public string SearchText
        {
            get => BlockFilter.Query ?? "";
            set => BlockFilter.Query = value ?? "";
        }
        public double ChoiceScroll;
        public double RowScroll;
        public double SupplyScroll;
        public bool Ruler
        {
            get => StageView.Ruler;
            set => StageView.Ruler = value;
        }
        public double PreviewYaw = SceneProjection.DefaultPreviewYaw;
        public double PreviewPitch = SceneProjection.DefaultPreviewPitch;
        public double PreviewScale = 1.0;
        public const double MinPreviewScale = 0.55, MaxPreviewScale = 2.2;
        public double MaxScaleForSquare(double baseSquarePx)
        {
            if (Storage == null || baseSquarePx <= 0) return MaxPreviewScale;
            var bounds = SceneBounds.FromStorage(Storage);
            if (!bounds.Valid) return MaxPreviewScale;
            return StageSceneRenderer.MaxZoom(bounds, baseSquarePx, 1.0, MaxPreviewScale);
        }

        public double EffectiveMaxPreviewScale
        {
            get
            {
                var l = lastLayout ?? ComputeLayout();
                return MaxScaleForSquare(l.PreviewSquare.W);
            }
        }

        public double EffectivePreviewScale(double baseSquarePx)
        {
            double max = MaxScaleForSquare(baseSquarePx);
            return Math.Clamp(PreviewScale, MinPreviewScale, max);
        }
        public const int PreviewResolution = 300;
        public bool AutoSpin;
        public bool Dragging;
        public int HoverRow = -1, HoverChoice = -1;
        public bool HoverPick;
        public double MouseX = -1000, MouseY = -1000;
        public int Revision, PreviewRevision;
        public bool Applied, Closed;
        public LoadedTexture PreviewTexture;
        private double dragStartX, dragStartY, dragStartYaw, dragStartPitch;
        private long lastDragRebuildMs;
        private double spinAccumulatorMs;

        public int Count => UsedIndices.Count;
        public int CompleteCount
        {
            get { int n = 0; foreach (var c in DraftCodes) if (!string.IsNullOrEmpty(c)) n++; return n; }
        }
        public bool IsComplete => CompleteCount == UsedIndices.Count;
        public bool DraftDiffers
        {
            get
            {
                for (int i = 0; i < DraftCodes.Length; i++)
                    if (!string.Equals(DraftCodes[i], EntryCodes[i], StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }

        // Embedded page inside the browser: no dialog lifecycle, Back/Cancel/Apply return to the host.
        public MaterialWindowController(ICoreClientAPI capi, string modelName, IEnumerable<byte> usedIndices,
            byte[][] palette, MaterialMapping mapping, Action<MaterialMapping> onApplied,
            VoxelsStorage previewStorage, Action onLoadRequested = null, Action onBack = null,
            Action onSearchVisibilityChanged = null, StageViewState stageView = null)
            : this(capi, modelName, usedIndices, palette, mapping, previewStorage, null, null, null,
                onApplied, null, onLoadRequested, onBack, onSearchVisibilityChanged, stageView)
        {
        }

        public MaterialWindowController(ICoreClientAPI capi, string modelName, IEnumerable<byte> usedIndices,
            byte[][] palette, MaterialMapping mapping, VoxelsStorage storage = null,
            bool? russian = null, IReadOnlyDictionary<string, int> inventoryOverride = null,
            IEnumerable<MaterialChoice> choicesOverride = null,
            Action<MaterialMapping> onApply = null, Action onClose = null, Action onLoadRequested = null,
            Action onBack = null, Action onSearchVisibilityChanged = null, StageViewState stageView = null)
        {
            Capi = capi;
            ModelName = NormalizeModelName(modelName);
            Strings = new MaterialStrings(russian ?? IsRussian());
            UsedIndices = usedIndices != null ? new List<byte>(usedIndices) : new List<byte>();
            Palette = palette;
            Storage = storage;
            EntryMapping = mapping != null ? mapping.Clone() : new MaterialMapping();
            this.onApply = onApply;
            this.onClose = onClose;
            this.onLoadRequested = onLoadRequested;
            this.onBack = onBack;
            this.onSearchVisibilityChanged = onSearchVisibilityChanged;
            StageView = stageView ?? new StageViewState();
            bool embedded = onBack != null;
            double maxTable = embedded ? MaterialWindowLayout.EmbeddedMaxTableW : MaterialWindowLayout.MaxTableW;
            double initialTable = embedded
                ? Math.Clamp(SharedUi.SavedPaneLeftWidth, MaterialWindowLayout.MinTableW, maxTable)
                : MaterialWindowLayout.DefaultTableW;
            PaneSplitter = new PaneSplitterState(
                initialTable, MaterialWindowLayout.MinTableW, maxTable, MaterialWindowLayout.SplitterGap);

            EntryCodes = new string[UsedIndices.Count];
            DraftCodes = new string[UsedIndices.Count];
            for (int i = 0; i < UsedIndices.Count; i++)
            {
                if (EntryMapping.TryGet(UsedIndices[i], out var loc))
                    EntryCodes[i] = NormalizeCode(loc.ToString());
                DraftCodes[i] = EntryCodes[i];
            }

            BuildColorAreas();
            if (choicesOverride != null)
            {
                foreach (var c in choicesOverride)
                {
                    if (c == null || string.IsNullOrEmpty(c.Code)) continue;
                    AddChoice(c, inventoryOverride == null);
                }
                if (inventoryOverride != null)
                    foreach (var kv in inventoryOverride) InventoryCounts[kv.Key] = kv.Value;
            }
            else
            {
                ScanGameInventoryAndChoices();
            }
            foreach (var c in Choices)
                if (c.Have <= 0 && InventoryCounts.TryGetValue(c.Code, out int have)) c.Have = have;
            SortChoices();
            Revision++;
        }

        public static bool IsRussian()
        {
            try
            {
                var inst = ModSettings.Instance;
                return inst != null && inst.Language == Lang.Language.Russian;
            }
            catch { return false; }
        }

        public static string NormalizeCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return null;
            try { return new AssetLocation(code).ToString(); }
            catch { return code; }
        }

        private void BuildColorAreas()
        {
            if (Storage == null) return;
            try
            {
                foreach (var kv in Storage.GetVoxelBlocks())
                {
                    var pos = kv.Key;
                    var bd = kv.Value;
                    if (pos == null || bd == null) continue;
                    var seen = new HashSet<byte>();
                    var br = new BlockRef(pos.X, pos.Y, pos.Z);
                    for (int x = 0; x < 16; x++)
                        for (int y = 0; y < 16; y++)
                            for (int z = 0; z < 16; z++)
                                if (bd.Voxels[x, y, z]) seen.Add(bd.MaterialIndex[x, y, z]);
                    foreach (int idxByte in seen)
                    {
                        byte idx = (byte)idxByte;
                        if (!colorAreas.TryGetValue(idx, out var set))
                        {
                            set = new HashSet<BlockRef>();
                            colorAreas[idx] = set;
                        }
                        set.Add(br);
                    }
                }
            }
            catch { }
            foreach (var kv in colorAreas) ColorBlockCounts[kv.Key] = kv.Value.Count;
        }

        private void AddChoice(MaterialChoice c, bool addHaveToInventory)
        {
            string code = NormalizeCode(c.Code);
            if (code == null) return;
            foreach (var existing in Choices)
                if (string.Equals(existing.Code, code, StringComparison.OrdinalIgnoreCase))
                {
                    if (c.Have > existing.Have) existing.Have = c.Have;
                    if (existing.Block == null) existing.Block = c.Block;
                    if (string.IsNullOrEmpty(existing.Name) || existing.Name == existing.Code) existing.Name = c.Name;
                    if (addHaveToInventory && c.Have > 0) InventoryCounts[code] = c.Have;
                    return;
                }
            var copy = new MaterialChoice { Code = code, Name = string.IsNullOrEmpty(c.Name) ? code : c.Name, Block = c.Block, Have = c.Have };
            Choices.Add(copy);
            if (addHaveToInventory && c.Have > 0) InventoryCounts[code] = c.Have;
        }

        private void ScanGameInventoryAndChoices()
        {
            if (Capi == null) return;
            var blocksByCode = new Dictionary<string, Block>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var invMgr = Capi.World?.Player?.InventoryManager;
                if (invMgr != null)
                {
                    ScanInventory(invMgr.GetOwnInventory(GlobalConstants.hotBarInvClassName), blocksByCode);
                    ScanInventory(invMgr.GetOwnInventory(GlobalConstants.backpackInvClassName), blocksByCode);
                }
            }
            catch { }

            foreach (var kv in blocksByCode)
            {
                InventoryCounts.TryGetValue(kv.Key, out int have);
                AddChoice(new MaterialChoice { Code = kv.Key, Name = SafeName(kv.Value), Block = kv.Value, Have = have }, false);
            }

            try
            {
                foreach (var block in BlockColorPicker.InventoryBlocks(Capi))
                {
                    if (block?.Code == null) continue;
                    string code = NormalizeCode(block.Code.ToString());
                    if (code == null) continue;
                    InventoryCounts.TryGetValue(code, out int have);
                    AddChoice(new MaterialChoice { Code = code, Name = SafeName(block), Block = block, Have = have }, false);
                }
            }
            catch { }

            foreach (var kv in EntryMapping.Assignments)
            {
                try
                {
                    var block = Capi.World?.GetBlock(new AssetLocation(kv.Value));
                    string code = NormalizeCode(kv.Value);
                    if (code == null) continue;
                    InventoryCounts.TryGetValue(code, out int have);
                    AddChoice(new MaterialChoice { Code = code, Name = block != null ? SafeName(block) : code, Block = block, Have = have }, false);
                }
                catch { }
            }

            try
            {
                var worldBlocks = Capi.World?.Blocks;
                if (worldBlocks != null)
                {
                    foreach (var block in worldBlocks)
                    {
                        if (block?.Code == null || block.BlockId == 0) continue;
                        try { if (block.IsLiquid()) continue; } catch { continue; }
                        if (!BlockColorPicker.IsBlockChisellable(Capi, block)) continue;
                        string code = NormalizeCode(block.Code.ToString());
                        if (code == null) continue;
                        InventoryCounts.TryGetValue(code, out int have);
                        AddChoice(new MaterialChoice { Code = code, Name = SafeName(block), Block = block, Have = have }, false);
                    }
                }
            }
            catch { }
        }

        private void ScanInventory(IEnumerable<ItemSlot> slots, Dictionary<string, Block> blocksByCode)
        {
            if (slots == null) return;
            foreach (var slot in slots)
            {
                var stack = slot?.Itemstack;
                if (stack == null || stack.Class != EnumItemClass.Block) continue;
                var block = stack.Block;
                if (block == null || block.Code == null || block.BlockId == 0) continue;
                try { if (block.IsLiquid()) continue; } catch { continue; }
                string code = NormalizeCode(block.Code.ToString());
                if (code == null) continue;
                int size = stack.StackSize > 0 ? stack.StackSize : 1;
                InventoryCounts[code] = InventoryCounts.TryGetValue(code, out int have) ? have + size : size;
                if (!blocksByCode.ContainsKey(code)) blocksByCode[code] = block;
            }
        }

        private string SafeName(Block block)
        {
            try
            {
                string n = block?.GetPlacedBlockName(Capi?.World, null);
                if (!string.IsNullOrWhiteSpace(n)) return n;
            }
            catch { }
            return block?.Code?.ToString() ?? "unknown";
        }

        private void SortChoices()
        {
            Choices.Sort((a, b) =>
            {
                int ha = a.Have > 0 ? 0 : 1, hb = b.Have > 0 ? 0 : 1;
                if (ha != hb) return ha - hb;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
        }

        public byte[] PaletteColor(int row)
        {
            byte p = UsedIndices[row];
            if (Palette != null && p < Palette.Length && Palette[p] != null && Palette[p].Length >= 3)
                return new[] { Palette[p][0], Palette[p][1], Palette[p][2] };
            return new byte[] { 120, 130, 125 };
        }

        public static string Hex(byte[] rgb)
            => "#" + rgb[0].ToString("X2") + rgb[1].ToString("X2") + rgb[2].ToString("X2");

        public string ResolveName(string code)
        {
            if (string.IsNullOrEmpty(code)) return "";
            foreach (var c in Choices)
                if (string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase)) return c.Name;
            try
            {
                var b = Capi?.World?.GetBlock(new AssetLocation(code));
                if (b != null) return SafeName(b);
            }
            catch { }
            return code;
        }

        public MaterialChoice FindChoice(string code)
        {
            if (string.IsNullOrEmpty(code)) return null;
            foreach (var c in Choices)
                if (string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase)) return c;
            return null;
        }

        public byte[] ColorForCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return new byte[] { 112, 132, 126 };
            if (colorCache.TryGetValue(code, out var cached)) return cached;
            byte[] rgb = null;
            try
            {
                var choice = FindChoice(code);
                var block = choice?.Block;
                if (block == null && Capi != null)
                    block = Capi.World?.GetBlock(new AssetLocation(code));
                if (block != null && Capi != null)
                    rgb = BlockColorPicker.SampleBlockColor(Capi, block, BlockColorPicker.PlayerSamplePos(Capi));
            }
            catch { }
            if (rgb == null || rgb.Length < 3) rgb = new byte[] { 112, 132, 126 };
            var result = new[] { rgb[0], rgb[1], rgb[2] };
            colorCache[code] = result;
            return result;
        }

        public List<MaterialChoice> FilteredChoices()
        {
            return CatalogFilters.FilterAndSort(Choices, BlockFilter.Query,
                BlockFilter.OnlyFavorites, c => IsBlockFavorite(c.Code), BlockFilter.SortDescending,
                c => c.Name ?? "", c => c.Code ?? "", c => c.Have > 0 ? -1 : 0);
        }

        public List<MaterialSupplyEntry> BuildSupplies()
        {
            var groups = new Dictionary<string, HashSet<BlockRef>>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            for (int i = 0; i < DraftCodes.Length; i++)
            {
                string code = DraftCodes[i];
                if (string.IsNullOrEmpty(code)) continue;
                if (!groups.TryGetValue(code, out var set))
                {
                    set = new HashSet<BlockRef>();
                    groups[code] = set;
                    order.Add(code);
                }
                if (colorAreas.TryGetValue(UsedIndices[i], out var area))
                    foreach (var br in area) set.Add(br);
            }
            var result = new List<MaterialSupplyEntry>();
            foreach (var code in order)
            {
                int need = groups[code].Count;
                InventoryCounts.TryGetValue(code, out int have);
                result.Add(new MaterialSupplyEntry
                {
                    Code = code,
                    Name = ResolveName(code),
                    Need = need,
                    Have = have,
                    Color = ColorForCode(code)
                });
            }
            return result;
        }

        public MaterialWindowLayout ComputeLayout()
        {
            var filtered = FilteredChoices();
            var layout = MaterialWindowLayout.Compute(Strings, Count, CompleteCount, filtered.Count,
                BuildSupplies(), PaneSplitter.EffectiveLeft, Embedded, Count);
            SupplyScroll = layout.MaxSupplyScroll <= 0 ? 0 : Math.Clamp(SupplyScroll, 0, layout.MaxSupplyScroll);
            RowScroll = layout.MaxRowScroll <= 0 ? 0 : Math.Clamp(RowScroll, 0, layout.MaxRowScroll);
            ChoiceScroll = layout.MaxChoiceScroll <= 0 ? 0 : Math.Clamp(ChoiceScroll, 0, layout.MaxChoiceScroll);
            lastLayout = layout;
            return layout;
        }

        private void WarnBlockFavorites(string error)
        {
            try { Capi?.Logger?.Warning("[AutoChisel] Material block favorites: " + error); } catch { }
        }

        private void EnsureBlockFavorites()
        {
            if (blockFavorites != null) return;
            blockFavorites = new HashSet<string>(
                CatalogFilters.LoadFavorites(ModPaths.StudioFavoritesFile("material-blocks"), WarnBlockFavorites),
                StringComparer.OrdinalIgnoreCase);
        }

        public bool IsBlockFavorite(string code)
        {
            string key = NormalizeCode(code);
            if (key == null) return false;
            EnsureBlockFavorites();
            return blockFavorites.Contains(key);
        }

        public bool ToggleBlockFavorite(string code)
        {
            string key = NormalizeCode(code);
            if (key == null) return false;
            EnsureBlockFavorites();
            bool favorite;
            if (blockFavorites.Remove(key)) favorite = false;
            else { blockFavorites.Add(key); favorite = true; }
            CatalogFilters.SaveFavorites(ModPaths.StudioFavoritesFile("material-blocks"), blockFavorites,
                WarnBlockFavorites);
            ResetChoiceView();
            Touch();
            return favorite;
        }

        public void OnSearchChanged(string text)
        {
            text = text ?? "";
            if (string.Equals(BlockFilter.Query ?? "", text, StringComparison.Ordinal)) return;
            BlockFilter.Query = text;
            ChoiceScroll = 0;
            HoverChoice = -1;
            if (TrialCode != null) { TrialCode = null; Touch(); RefreshPreview(); }
            else Touch();
        }

        public void ToggleBlockFavoritesOnly()
        {
            BlockFilter.OnlyFavorites = !BlockFilter.OnlyFavorites;
            ResetChoiceView();
            Touch();
        }

        public void ToggleBlockSort()
        {
            BlockFilter.SortDescending = !BlockFilter.SortDescending;
            ResetChoiceView();
            Touch();
        }

        private void ResetChoiceView()
        {
            ChoiceScroll = 0;
            HoverChoice = -1;
            if (TrialCode != null) { TrialCode = null; RefreshPreview(); }
        }

        private void ResetChoiceFilter()
        {
            BlockFilter.Query = "";
            BlockFilter.OnlyFavorites = false;
            BlockFilter.SortDescending = false;
            ChoiceScroll = 0;
            HoverChoice = -1;
        }

        public void SetBlockSearchFocused(bool focused)
        {
            focused = focused && SearchOpen;
            if (BlockSearchFocused == focused) return;
            BlockSearchFocused = focused;
            Touch();
        }

        public bool RequestGuide()
        {
            if (Closed || EditRow >= 0 || PaneSplitter.Dragging) return false;
            if (MaterialWindowBlockSearch.IsFocused(BlockSearchComposer)) return false;
            if (OnGuideRequested == null) return false;
            OnGuideRequested();
            return true;
        }

        public bool SetSupplyScroll(double value, MaterialWindowLayout layout)
        {
            double max = layout?.MaxSupplyScroll ?? 0;
            double next = max <= 0 ? 0 : Math.Clamp(value, 0, max);
            if (Math.Abs(next - SupplyScroll) < 0.0001) return false;
            SupplyScroll = next;
            Touch();
            return true;
        }

        public void Touch()
        {
            bool open = EditRow >= 0;
            if (!open) BlockSearchFocused = false;
            Revision++;
            if (open != searchOpenNotified)
            {
                searchOpenNotified = open;
                lastLayout = null;
                onSearchVisibilityChanged?.Invoke();
            }
        }

        public void RefreshPreview()
        {
            DisposePreview();
            if (Storage == null || Capi == null) { PreviewRevision++; return; }
            try
            {
                if (Storage.GetBlockCount() == 0) { PreviewRevision++; return; }
                var map = EffectiveMapping(true);
                byte[][] ov = null;
                try { ov = BlockColorPicker.BuildPaletteOverride(Capi, map, UsedIndices); }
                catch { }
                int texSize = PreviewResolution;
                PreviewTexture = ModelPreview.CreatePreviewTexture3D(Capi, Storage, texSize,
                    PreviewYaw, PreviewPitch, ov);
            }
            catch { PreviewTexture = null; }
            PreviewRevision++;
        }

        public void UpdatePreviewView()
        {
            if (PreviewTexture is GpuPreviewTexture gpu && !gpu.Disposed && !gpu.RenderFailed)
            {
                gpu.SetView(PreviewYaw, PreviewPitch);
                PreviewRevision++;
                return;
            }
            RefreshPreview();
        }

        public void DisposePreview()
        {
            try { PreviewTexture?.Dispose(); } catch { }
            PreviewTexture = null;
        }

        public void Dispose()
        {
            PaneSplitter.Cancel();
            DisposePreview();
        }

        internal static string NormalizeModelName(string modelName)
        {
            string name = (modelName ?? "").Trim();
            if (name.Length == 0) return "";
            try { name = System.IO.Path.GetFileName(name); } catch { }
            if (name.Length > 0 && name.IndexOf('.') < 0) name += ".vox";
            return name;
        }

        public MaterialMapping EffectiveMapping(bool includeTrial)
        {
            var map = EntryMapping.Clone();
            for (int i = 0; i < UsedIndices.Count; i++)
            {
                map.Unassign(UsedIndices[i]);
                string code = includeTrial && EditRow == i && !string.IsNullOrEmpty(TrialCode) ? TrialCode : DraftCodes[i];
                if (!string.IsNullOrEmpty(code))
                {
                    try { map.Assign(UsedIndices[i], new AssetLocation(code)); }
                    catch { }
                }
            }
            return map;
        }

        public void PickRow(int row)
        {
            if (row < 0 || row >= Count) return;
            EditRow = row;
            bool hadTrial = TrialCode != null;
            TrialCode = null;
            ResetChoiceFilter();
            Touch();
            if (hadTrial) RefreshPreview();
        }

        public void ClosePopup()
        {
            if (EditRow < 0) return;
            bool hadTrial = TrialCode != null;
            EditRow = -1;
            TrialCode = null;
            ResetChoiceFilter();
            Touch();
            if (hadTrial) RefreshPreview();
        }

        public void SetDraftRow(int row, string code)
        {
            if (row < 0 || row >= Count) return;
            DraftCodes[row] = NormalizeCode(code);
            Source = null;
            EditRow = -1;
            TrialCode = null;
            ResetChoiceFilter();
            Touch();
            RefreshPreview();
        }

        public void ClearRow(int row)
        {
            if (row < 0 || row >= Count || DraftCodes[row] == null) return;
            DraftCodes[row] = null;
            Source = null;
            Touch();
            RefreshPreview();
        }

        public void ResetDraft()
        {
            if (!DraftDiffers) return;
            for (int i = 0; i < DraftCodes.Length; i++) DraftCodes[i] = EntryCodes[i];
            Source = null;
            EditRow = -1;
            TrialCode = null;
            ResetChoiceFilter();
            Touch();
            RefreshPreview();
        }

        public void SetTrial(string code)
        {
            code = NormalizeCode(code);
            if (string.Equals(TrialCode, code, StringComparison.OrdinalIgnoreCase)) return;
            TrialCode = code;
            Touch();
            RefreshPreview();
        }

        public bool Apply()
        {
            if (Closed || Applied || !IsComplete) return false;
            var result = EntryMapping.Clone();
            for (int i = 0; i < UsedIndices.Count; i++)
            {
                result.Unassign(UsedIndices[i]);
                string code = DraftCodes[i];
                if (!string.IsNullOrEmpty(code))
                {
                    try { result.Assign(UsedIndices[i], new AssetLocation(code)); }
                    catch { }
                }
            }
            Applied = true;
            if (Embedded)
            {
                for (int i = 0; i < UsedIndices.Count; i++)
                {
                    EntryCodes[i] = DraftCodes[i];
                    EntryMapping.Unassign(UsedIndices[i]);
                    if (!string.IsNullOrEmpty(DraftCodes[i]))
                    {
                        try { EntryMapping.Assign(UsedIndices[i], new AssetLocation(DraftCodes[i])); }
                        catch { }
                    }
                }
                Source = null;
                EditRow = -1;
                TrialCode = null;
                ResetChoiceFilter();
                Touch();
                onApply?.Invoke(result);
                onBack?.Invoke();
                return true;
            }
            Closed = true;
            onApply?.Invoke(result);
            onClose?.Invoke();
            return true;
        }

        public void Cancel()
        {
            if (Closed) return;
            if (Embedded)
            {
                for (int i = 0; i < DraftCodes.Length; i++) DraftCodes[i] = EntryCodes[i];
                Source = null;
                EditRow = -1;
                TrialCode = null;
                ResetChoiceFilter();
                Touch();
                RefreshPreview();
                onBack?.Invoke();
                return;
            }
            Closed = true;
            onClose?.Invoke();
        }

        public void Back()
        {
            if (Closed) return;
            if (!Embedded) { Cancel(); return; }
            if (EditRow >= 0) ClosePopup();
            onBack?.Invoke();
        }

        public void RequestPlacement()
        {
            if (Closed || onLoadRequested == null) return;
            Closed = true;
            onClose?.Invoke();
            onLoadRequested();
        }

        public bool ApplyAutoPickFromPool(IList<Block> pool, string sourceName)
        {
            if (pool == null || pool.Count == 0) return false;
            var picked = new MaterialMapping();
            BlockColorPicker.AutoPick(Capi, picked, UsedIndices, Palette, pool);
            ApplyAutoPickedMapping(picked, sourceName);
            return true;
        }

        internal void ApplyAutoPickedMapping(MaterialMapping picked, string sourceName)
        {
            if (picked == null) return;
            for (int i = 0; i < UsedIndices.Count; i++)
            {
                string code = null;
                if (picked.TryGet(UsedIndices[i], out var loc)) code = NormalizeCode(loc.ToString());
                DraftCodes[i] = code ?? DraftCodes[i];
            }
            Source = sourceName;
            EditRow = -1;
            TrialCode = null;
            ResetChoiceFilter();
            Touch();
            RefreshPreview();
        }

        public bool AutoPickInventory()
        {
            if (Capi == null) return false;
            IList<Block> pool = BlockColorPicker.InventoryBlocks(Capi);
            return ApplyAutoPickFromPool(pool, "inventory");
        }

        public bool AutoPickAllBlocks()
        {
            if (Capi == null) return false;
            IList<Block> pool = BlockColorPicker.AllGameBlocks(Capi);
            return ApplyAutoPickFromPool(pool, "all");
        }

        public void ToggleAutoSpin()
        {
            AutoSpin = !AutoSpin;
            Touch();
        }

        public bool ToggleRuler()
        {
            StageView.ToggleRuler();
            Touch();
            return true;
        }

        public void HomeCamera()
        {
            PreviewYaw = SceneProjection.DefaultPreviewYaw;
            PreviewPitch = SceneProjection.DefaultPreviewPitch;
            PreviewScale = 1.0;
            AutoSpin = false;
            Touch();
            RefreshPreview();
        }

        public void ZoomBy(double delta)
        {
            double max = EffectiveMaxPreviewScale;
            double current = Math.Clamp(PreviewScale, MinPreviewScale, max);
            double next = StageSceneRenderer.NextZoom(current, delta, MinPreviewScale, max, MaxPreviewScale);
            if (Math.Abs(next - PreviewScale) < 0.0001) return;
            PreviewScale = next;
            Touch();
        }

        public void StartDrag(double x, double y)
        {
            // Like the reference #mat canvas, dragging hands control back to the mouse.
            if (AutoSpin) { AutoSpin = false; Touch(); }
            Dragging = true;
            dragStartX = x; dragStartY = y;
            dragStartYaw = PreviewYaw; dragStartPitch = PreviewPitch;
        }

        public void DragTo(double x, double y)
        {
            if (!Dragging) return;
            SharedUi.ApplyPreviewDrag(ref PreviewYaw, ref PreviewPitch,
                dragStartYaw, dragStartPitch, x - dragStartX, y - dragStartY);
            long now = Capi?.ElapsedMilliseconds ?? 0;
            if (now == 0 || SharedUi.ShouldRebuildPreviewDrag(now, lastDragRebuildMs))
            {
                lastDragRebuildMs = now;
                UpdatePreviewView();
            }
        }

        public void EndDrag()
        {
            if (!Dragging) return;
            Dragging = false;
            UpdatePreviewView();
        }

        public void Tick(float deltaTime)
        {
            if (!AutoSpin || Dragging) return;
            PreviewYaw += deltaTime * 0.57;
            spinAccumulatorMs += deltaTime * 1000.0;
            if (PreviewTexture is GpuPreviewTexture gpu && !gpu.Disposed && !gpu.RenderFailed)
            {
                gpu.SetView(PreviewYaw, PreviewPitch);
            }
            else if (spinAccumulatorMs >= SharedUi.PreviewRebuildIntervalMs || Capi == null)
            {
                spinAccumulatorMs = 0;
                RefreshPreview();
            }
        }

        public bool HandleEscape()
        {
            if (EditRow >= 0)
            {
                ClosePopup();
                return true;
            }
            if (Embedded)
            {
                Back();
                return true;
            }
            Cancel();
            return true;
        }

        public bool HandleEnter()
        {
            if (EditRow < 0) return false;
            var list = FilteredChoices();
            if (list.Count == 0) return true;
            SetDraftRow(EditRow, list[0].Code);
            return true;
        }
    }
}
