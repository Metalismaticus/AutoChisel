using System;
using System.Collections.Generic;
using Cairo;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    /// <summary>
    /// Shared two-column guide used by every browser tab and the Materials page.
    /// Topics stay readable on the left; the right side reserves a 16:9 media slot.
    /// </summary>
    internal static class SharedGuide
    {
        internal enum GuideBlockKind { Heading, Paragraph, ListItem, Code, Image }

        internal sealed class GuideSpan
        {
            public string Text;
            public bool Bold;
            public bool Italic;
            public bool Code;
            public bool Accent;
        }

        internal sealed class GuideBlock
        {
            public GuideBlockKind Kind;
            public int Level = 1;
            public string Marker;
            public int Depth;
            public string Caption;
            public readonly List<GuideSpan> Spans = new List<GuideSpan>();
        }

        private sealed class WordPiece
        {
            public string Text;
            public bool Bold, Italic, Code, Accent, SpaceBefore;
        }

        private sealed class GuideRow
        {
            public List<GuideSpan> Runs = new List<GuideSpan>();
            public bool Heading;
            public double X, Y, LineH, BaselineOffset;
            public double FontSize = 13;
            public string Marker;
            public double MarkerX;
        }

        private sealed class GuideState
        {
            public double Scroll;
            public double MaxScroll;
            public double ContentHeight;
            public double HitX, HitY, HitW, HitH;
            public ThinScrollbarElement Bar;
            public readonly List<GuideRow> Rows = new List<GuideRow>();
            public int LayoutRevision;
            public double LayoutScale = 1;
            public string Caption;
        }

        private static readonly Dictionary<string, GuideState> States =
            new Dictionary<string, GuideState>(StringComparer.Ordinal);

        private const double Pad = 20;
        private const double HeaderH = 52;
        private const double BottomH = 54;
        private const double AnimRatio = 9.0 / 16.0;

        private static GuideState StateFor(string key)
        {
            key = key ?? "";
            if (!States.TryGetValue(key, out var state))
            {
                state = new GuideState();
                States[key] = state;
            }
            return state;
        }

        internal static List<(string Heading, string Body)> ModelsTopics()
        {
            return new List<(string Heading, string Body)>
            {
                (Lang.T("Browse models"),
                    Lang.T("Use search, favorites and sorting to find a model. Select a card to inspect its preview and stats.")),
                (Lang.T("Inspect and place"),
                    Lang.T("Drag the preview to rotate and wheel to zoom. Press «Place in world» to use the selected model.")),
                (Lang.T("Model materials"),
                    Lang.T("Colored models can map palette colors to in-game blocks with the Materials button. Popular colors appear as swatches next to it.")),
                (Lang.T("Model storage"),
                    Lang.T("Models live in autochisel/models/. Use the Copy button in the header to capture a world region as a new model."))
            };
        }

        internal static List<(string Heading, string Body)> MaterialsTopics()
        {
            return new List<(string Heading, string Body)>
            {
                (Lang.T("Palette rows"),
                    Lang.T("Each color in the model palette has its own row. Open a row to assign an in-game block to that color.")),
                (Lang.T("Block search"),
                    Lang.T("Search blocks by name or code, mark favorites and sort the list. Pick a block to assign it to the color.")),
                (Lang.T("Mapping"),
                    Lang.T("Press «Apply» when every color has a block. Only Apply applies the assignments.")),
                (Lang.T("Preview controls"),
                    Lang.T("Drag the preview to rotate and wheel to zoom. The view buttons stay available while choosing materials."))
            };
        }

        internal static void Add(GuiComposer comp, ICoreClientAPI capi, ElementBounds bounds, string key,
            string title, IReadOnlyList<(string Heading, string Body)> topics, Action onClose)
        {
            var topicCopy = new List<(string Heading, string Body)>();
            if (topics != null) topicCopy.AddRange(topics);
            AddCore(comp, capi, bounds, key, title, onClose,
                (ctx, bb, state) => DrawTopics(ctx, bb, title, topicCopy, state));
        }

        internal static void AddMarkdown(GuiComposer comp, ICoreClientAPI capi, ElementBounds bounds, string key,
            string title, string markdown, Action onClose, byte[] packageGif = null)
        {
            string copy = markdown ?? "";
            var image = FindImage(ParseMarkdown(copy));
            AddCore(comp, capi, bounds, key, title, onClose,
                (ctx, bb, state) => DrawMarkdown(ctx, bb, title, copy, state),
                image != null ? packageGif : null, image?.Caption ?? "");
        }

        private static GuideBlock FindImage(List<GuideBlock> blocks)
        {
            foreach (var block in blocks)
                if (block != null && block.Kind == GuideBlockKind.Image) return block;
            return null;
        }

        private static void AddCore(GuiComposer comp, ICoreClientAPI capi, ElementBounds bounds, string key,
            string title, Action onClose, Action<Context, ElementBounds, GuideState> draw,
            byte[] packageGif = null, string caption = "")
        {
            if (comp == null || bounds == null) return;
            var state = StateFor(key);
            state.Caption = caption;
            double bx = bounds.fixedX, by = bounds.fixedY, bw = bounds.fixedWidth, bh = bounds.fixedHeight;
            double bodyX = bx + Pad;
            double bodyY = by + HeaderH;
            double bodyW = Math.Max(40, bw - 2 * Pad);
            double bodyH = Math.Max(20, bh - HeaderH - BottomH);
            double animW = Math.Min(430, bodyW * 0.45);
            double animH = animW * AnimRatio;
            if (animH > bodyH)
            {
                animH = bodyH;
                animW = animH / AnimRatio;
            }
            double animX = bx + bw - Pad - animW;
            double animY = bodyY + Math.Max(0, (bodyH - animH) * 0.5);
            double leftW = Math.Max(120, bodyW - animW - 28);

            comp.AddStaticCustomDraw(bounds, (ctx, surface, bb) => draw(ctx, bb, state));
            // Shared thin scrollbar sits in the gap between topics and the 16:9 media slot.
            state.Bar = new ThinScrollbarElement(capi,
                ElementBounds.Fixed(bodyX + leftW + 2, bodyY, 10, bodyH),
                v => state.Scroll = v);
            comp.AddInteractiveElement(state.Bar, "guideScrollBar");
            comp.AddInteractiveElement(new GuideScrollElement(capi, state, ElementBounds.Fixed(bodyX, bodyY, leftW, bodyH)),
                "guideScroll");
            GuideAnimation.Add(comp, capi, ElementBounds.Fixed(animX, animY, animW, animH), key, packageGif);
            if (!string.IsNullOrEmpty(caption))
            {
                double captionY = animY + animH + 4;
                double captionH = Math.Max(0, bodyY + bodyH - captionY - 2);
                if (captionH > 8)
                {
                    string copyCaption = caption;
                    comp.AddStaticCustomDraw(ElementBounds.Fixed(animX, captionY, animW, captionH),
                        (ctx, surface, cb) => DrawCaption(ctx, cb, copyCaption));
                }
            }
            if (onClose != null)
            {
                var backBounds = ElementBounds.Fixed(bx + bw - 182, by + bh - 50, 170, 34);
                comp.AddVoxelButton(capi, Lang.T("Back to preview"), () => { onClose(); return true; },
                    backBounds, "guideBack", VoxelButtonStyle.Normal, 14f, false, true, "home", 18f);
            }
        }

        internal static void AddMaterials(GuiComposer comp, ICoreClientAPI capi, ElementBounds bounds, Action onClose)
        {
            Add(comp, capi, bounds, "materials", Lang.T("Materials"), MaterialsTopics(), onClose);
        }

        internal static bool ScrollAt(string key, double mouseX, double mouseY, MouseWheelEventArgs args)
        {
            if (args == null || args.delta == 0 || args.IsHandled) return false;
            if (!States.TryGetValue(key ?? "", out var state)) return false;
            if (mouseX < state.HitX || mouseX > state.HitX + state.HitW ||
                mouseY < state.HitY || mouseY > state.HitY + state.HitH) return false;
            double before = state.Scroll;
            ScrollBy(state, -Math.Sign(args.delta) * 60 * GuiElement.scaled(1));
            if (Math.Abs(state.Scroll - before) <= 0.001) return false;
            args.SetHandled(true);
            return true;
        }

        private static void ScrollBy(GuideState state, double delta)
        {
            double next = Math.Clamp(state.Scroll + delta, 0, Math.Max(0, state.MaxScroll));
            if (Math.Abs(next - state.Scroll) < 0.001) return;
            state.Scroll = next;
            state.Bar?.SetScroll(state.Scroll);
        }

        internal static double ScrollOffset(string key) =>
            States.TryGetValue(key ?? "", out var state) ? state.Scroll : 0;

        private sealed class GuideScrollElement : GuiElement
        {
            private readonly ICoreClientAPI capi;
            private readonly GuideState state;
            private LoadedTexture texture;
            private int drawnRevision = -1;
            private int drawnW, drawnH;
            private double drawnScroll = double.NaN;

            public GuideScrollElement(ICoreClientAPI capi, GuideState state, ElementBounds bounds)
                : base(capi, bounds)
            {
                this.capi = capi;
                this.state = state;
            }

            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
            }

            public override void RenderInteractiveElements(float deltaTime)
            {
                if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
                int iw = Math.Max(1, (int)Math.Ceiling(Bounds.OuterWidth));
                int ih = Math.Max(1, (int)Math.Ceiling(Bounds.OuterHeight));
                if (texture == null || drawnRevision != state.LayoutRevision ||
                    drawnW != iw || drawnH != ih || Math.Abs(drawnScroll - state.Scroll) > 0.01)
                    ComposeBody(iw, ih);
                if (texture != null && texture.TextureId != 0)
                    capi.Render.Render2DTexturePremultipliedAlpha(texture.TextureId,
                        (float)Bounds.renderX, (float)Bounds.renderY,
                        (float)Bounds.OuterWidth, (float)Bounds.OuterHeight, 52f);
            }

            private void ComposeBody(int iw, int ih)
            {
                double sc = state.LayoutScale > 0 ? state.LayoutScale : GuiElement.scaled(1);
                using var surface = new ImageSurface(Format.ARGB32, iw, ih);
                using (var ctx = new Context(surface))
                {
                    ctx.Rectangle(0, 0, iw, ih);
                    ctx.Clip();
                    double offset = -state.Scroll;
                    foreach (var row in state.Rows)
                    {
                        double rowTop = offset + row.Y;
                        double lineH = row.LineH > 0 ? row.LineH : 17 * sc;
                        if (rowTop + lineH + 2 * sc < 0 || rowTop > ih) continue;
                        double baseline = rowTop + (row.BaselineOffset > 0
                            ? row.BaselineOffset : row.FontSize * 0.78);
                        if (!string.IsNullOrEmpty(row.Marker))
                        {
                            UiFonts.Select(ctx, FontWeight.Normal);
                            ctx.SetFontSize(GuiElement.scaled(row.FontSize));
                            VoxelTheme.SetColor(ctx, 139, 228, 197, 0.96);
                            ctx.MoveTo(row.MarkerX, baseline);
                            ctx.ShowText(row.Marker);
                        }
                        double rx = row.X;
                        foreach (var run in row.Runs)
                        {
                            if (run == null || string.IsNullOrEmpty(run.Text)) continue;
                            if (row.Heading)
                            {
                                UiFonts.SelectMono(ctx, FontWeight.Bold);
                                ctx.SetFontSize(GuiElement.scaled(row.FontSize));
                                VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
                            }
                            else
                            {
                                UiFonts.Select(ctx, run.Code, run.Bold ? FontWeight.Bold : FontWeight.Normal,
                                    run.Italic ? FontSlant.Italic : FontSlant.Normal);
                                ctx.SetFontSize(GuiElement.scaled(row.FontSize));
                                if (run.Accent) VoxelTheme.SetColor(ctx, 139, 228, 197, 0.96);
                                else if (run.Code) VoxelTheme.SetColor(ctx, 205, 222, 176, 0.96);
                                else VoxelTheme.SetColor(ctx, 178, 200, 192, 0.94);
                            }
                            ctx.MoveTo(rx, baseline);
                            ctx.ShowText(run.Text);
                            rx += Advance(ctx, run.Text);
                        }
                    }
                }
                if (texture == null) texture = new LoadedTexture(capi);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref texture);
                drawnRevision = state.LayoutRevision;
                drawnW = iw;
                drawnH = ih;
                drawnScroll = state.Scroll;
            }

            public override void Dispose()
            {
                try { texture?.Dispose(); } catch { }
                texture = null;
                base.Dispose();
            }

            public override void OnMouseWheel(ICoreClientAPI api, MouseWheelEventArgs args)
            {
                if (args == null || args.delta == 0 || args.IsHandled) return;
                if (!Bounds.PointInside((int)api.Input.MouseX, (int)api.Input.MouseY)) return;
                double before = state.Scroll;
                ScrollBy(state, -Math.Sign(args.delta) * 60 * GuiElement.scaled(1));
                if (Math.Abs(state.Scroll - before) > 0.001) args.SetHandled(true);
            }
        }

        private static (double Sc, double TopicsW, double BodyH, double LeftW) BeginLayout(
            Context ctx, ElementBounds bb, string title, GuideState state)
        {
            double sc = GuiElement.scaled(1);
            VoxelTheme.DrawInset(ctx, bb.drawX, bb.drawY, bb.InnerWidth, bb.InnerHeight);
            double x = bb.drawX + Pad * sc;
            double top = bb.drawY + 18 * sc;
            double textW = Math.Max(80, bb.InnerWidth - 2 * Pad * sc);
            double bodyH = Math.Max(20 * sc, bb.InnerHeight - HeaderH * sc - BottomH * sc);
            double bodyW = Math.Max(40 * sc, bb.InnerWidth - 2 * Pad * sc);
            double animW = Math.Min(430 * sc, bodyW * 0.45);
            double animH = animW * AnimRatio;
            if (animH > bodyH)
            {
                animH = bodyH;
                animW = animH / AnimRatio;
            }
            double leftW = Math.Max(120 * sc, bodyW - animW - 28 * sc);
            UiFonts.SelectMono(ctx, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(16));
            VoxelTheme.SetColor(ctx, 139, 228, 197, 0.98);
            DrawText(ctx, FitText(ctx, Lang.T("Guide") + " · " + (title ?? ""), textW), x, top);

            double topicsW = Math.Max(80, leftW - 14 * sc);
            state.Rows.Clear();
            state.LayoutScale = sc;
            return (sc, topicsW, bodyH, leftW);
        }

        private static void FinishLayout(Context ctx, ElementBounds bb, GuideState state,
            (double Sc, double TopicsW, double BodyH, double LeftW) layout, double y)
        {
            double sc = layout.Sc;
            state.LayoutRevision++;
            state.ContentHeight = y;
            state.MaxScroll = Math.Max(0, y - layout.BodyH);
            state.Scroll = Math.Clamp(state.Scroll, 0, state.MaxScroll);
            state.HitX = bb.renderX + Pad * sc;
            state.HitY = bb.renderY + HeaderH * sc;
            state.HitW = layout.LeftW + 16 * sc;
            state.HitH = layout.BodyH;
            if (state.Bar != null)
            {
                state.Bar.SetHeights(layout.BodyH, y);
                state.Bar.SetScroll(state.Scroll);
                state.Scroll = state.Bar.ScrollPx;
            }
            UiFonts.Select(ctx, FontWeight.Normal);
        }

        private static void DrawTopics(Context ctx, ElementBounds bb, string title,
            List<(string Heading, string Body)> topics, GuideState state)
        {
            var layout = BeginLayout(ctx, bb, title, state);
            LayoutTopics(ctx, topics, layout.TopicsW, layout.Sc, state.Rows, out double y);
            FinishLayout(ctx, bb, state, layout, y);
        }

        private static void DrawMarkdown(Context ctx, ElementBounds bb, string title, string markdown,
            GuideState state)
        {
            var layout = BeginLayout(ctx, bb, title, state);
            LayoutMarkdown(ctx, ParseMarkdown(markdown), layout.TopicsW, layout.Sc, state.Rows, out double y);
            FinishLayout(ctx, bb, state, layout, y);
        }

        private static void LayoutTopics(Context ctx, List<(string Heading, string Body)> topics,
            double maxWidth, double sc, List<GuideRow> rows, out double y)
        {
            rows.Clear();
            y = 0;
            if (topics == null) return;
            foreach (var topic in topics)
            {
                UiFonts.SelectMono(ctx, FontWeight.Bold);
                ctx.SetFontSize(GuiElement.scaled(13));
                var headingLines = WrapLines(ctx, topic.Heading ?? "", maxWidth);
                if (headingLines.Count == 0) headingLines.Add("");
                double headingAscent = ctx.FontExtents.Ascent;
                foreach (var line in headingLines)
                {
                    rows.Add(new GuideRow
                    {
                        Runs = new List<GuideSpan> { new GuideSpan { Text = line } },
                        Heading = true, X = 0, Y = y, FontSize = 13, LineH = 17 * sc,
                        BaselineOffset = headingAscent
                    });
                    y += 17 * sc;
                }
                y += 3 * sc;
                UiFonts.Select(ctx, FontWeight.Normal);
                ctx.SetFontSize(GuiElement.scaled(13));
                var lines = WrapLines(ctx, topic.Body ?? "", maxWidth);
                double bodyAscent = ctx.FontExtents.Ascent;
                foreach (var line in lines)
                {
                    rows.Add(new GuideRow
                    {
                        Runs = new List<GuideSpan> { new GuideSpan { Text = line } },
                        X = 0, Y = y, FontSize = 13, LineH = 17 * sc,
                        BaselineOffset = bodyAscent
                    });
                    y += 17 * sc;
                }
                y += 11 * sc;
            }
        }

        /// <summary>Parses package guide markdown: ATX headings, paragraphs, lists, fenced code and inline emphasis.</summary>
        internal static List<GuideBlock> ParseMarkdown(string markdown)
        {
            var blocks = new List<GuideBlock>();
            if (string.IsNullOrEmpty(markdown)) return blocks;
            string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var paragraph = new List<string>();
            var codeLines = new List<string>();
            bool inFence = false;

            void FlushParagraph()
            {
                if (paragraph.Count == 0) return;
                string text = string.Join(" ", paragraph);
                paragraph.Clear();
                if (string.IsNullOrWhiteSpace(text)) return;
                var block = new GuideBlock { Kind = GuideBlockKind.Paragraph };
                block.Spans.AddRange(ParseInline(text));
                if (block.Spans.Count > 0) blocks.Add(block);
            }

            void FlushCode()
            {
                if (codeLines.Count == 0) return;
                foreach (string codeLine in codeLines)
                {
                    var block = new GuideBlock { Kind = GuideBlockKind.Code };
                    if (codeLine.Length > 0) block.Spans.Add(new GuideSpan { Text = codeLine, Code = true });
                    blocks.Add(block);
                }
                codeLines.Clear();
            }

            foreach (string rawLine in lines)
            {
                string line = rawLine.TrimEnd();
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    if (inFence) { FlushCode(); inFence = false; }
                    else { FlushParagraph(); inFence = true; }
                    continue;
                }
                if (inFence)
                {
                    codeLines.Add(line);
                    continue;
                }
                if (trimmed.Length == 0)
                {
                    FlushParagraph();
                    continue;
                }
                if (TryParseGuideImage(trimmed, out string caption))
                {
                    FlushParagraph();
                    blocks.Add(new GuideBlock { Kind = GuideBlockKind.Image, Caption = caption });
                    continue;
                }

                int hashes = 0;
                while (hashes < trimmed.Length && hashes < 6 && trimmed[hashes] == '#') hashes++;
                if (hashes > 0 && (hashes == trimmed.Length || trimmed[hashes] == ' ' || trimmed[hashes] == '\t'))
                {
                    FlushParagraph();
                    string headingText = trimmed.Substring(hashes).Trim();
                    int hashStart = headingText.Length;
                    while (hashStart > 0 && headingText[hashStart - 1] == '#') hashStart--;
                    if (hashStart < headingText.Length &&
                        (hashStart == 0 || headingText[hashStart - 1] == ' ' || headingText[hashStart - 1] == '\t'))
                        headingText = headingText.Substring(0, hashStart).TrimEnd();
                    if (headingText.Length == 0) continue;
                    var heading = new GuideBlock { Kind = GuideBlockKind.Heading, Level = hashes };
                    heading.Spans.AddRange(ParseInline(headingText));
                    if (heading.Spans.Count > 0) blocks.Add(heading);
                    continue;
                }
                if (trimmed.Length >= 3 && IsRule(trimmed))
                {
                    FlushParagraph();
                    continue;
                }

                int indent = 0;
                while (indent < line.Length && line[indent] == ' ') indent++;
                string rest = line.Substring(Math.Min(indent, line.Length));
                if (rest.Length >= 2 && (rest[0] == '-' || rest[0] == '*' || rest[0] == '+') &&
                    (rest[1] == ' ' || rest[1] == '\t'))
                {
                    FlushParagraph();
                    AddListItem(blocks, "•", indent / 2, rest.Substring(2).Trim());
                    continue;
                }
                int digits = 0;
                while (digits < rest.Length && digits < 4 && char.IsDigit(rest[digits])) digits++;
                if (digits > 0 && digits + 1 < rest.Length &&
                    (rest[digits] == '.' || rest[digits] == ')') &&
                    (rest[digits + 1] == ' ' || rest[digits + 1] == '\t'))
                {
                    FlushParagraph();
                    AddListItem(blocks, rest.Substring(0, digits) + ".", indent / 2,
                        rest.Substring(digits + 2).Trim());
                    continue;
                }
                paragraph.Add(trimmed);
            }
            FlushParagraph();
            if (inFence) FlushCode();
            return blocks;
        }

        private static bool TryParseGuideImage(string trimmed, out string caption)
        {
            caption = null;
            if (trimmed.Length < 15 || !trimmed.StartsWith("![", StringComparison.Ordinal) ||
                !trimmed.EndsWith(")", StringComparison.Ordinal)) return false;
            int sep = trimmed.LastIndexOf("](", StringComparison.Ordinal);
            if (sep < 2) return false;
            string target = trimmed.Substring(sep + 2, trimmed.Length - sep - 3).Trim();
            if (!string.Equals(target, "guide.gif", StringComparison.OrdinalIgnoreCase)) return false;
            caption = trimmed.Substring(2, sep - 2);
            return true;
        }

        private static bool IsRule(string trimmed)
        {
            char c = trimmed[0];
            if (c != '-' && c != '*' && c != '_') return false;
            int count = 0;
            foreach (char ch in trimmed)
            {
                if (ch == c) count++;
                else if (!char.IsWhiteSpace(ch)) return false;
            }
            return count >= 3;
        }

        private static void AddListItem(List<GuideBlock> blocks, string marker, int depth, string text)
        {
            var block = new GuideBlock { Kind = GuideBlockKind.ListItem, Marker = marker, Depth = depth };
            block.Spans.AddRange(ParseInline(text));
            blocks.Add(block);
        }

        /// <summary>Inline markdown emphasis: **bold**, *italic*, `code`, with escapes and literal unmatched markers.</summary>
        internal static List<GuideSpan> ParseInline(string text)
        {
            var spans = new List<GuideSpan>();
            if (string.IsNullOrEmpty(text)) return spans;
            var current = new System.Text.StringBuilder();
            bool bold = false, italic = false;

            void AddSpan(string value, bool b, bool i, bool code)
            {
                if (string.IsNullOrEmpty(value)) return;
                if (spans.Count > 0)
                {
                    var last = spans[spans.Count - 1];
                    if (last.Bold == b && last.Italic == i && last.Code == code && !last.Accent)
                    {
                        last.Text += value;
                        return;
                    }
                }
                spans.Add(new GuideSpan { Text = value, Bold = b, Italic = i, Code = code });
            }
            void Flush()
            {
                if (current.Length == 0) return;
                AddSpan(current.ToString(), bold, italic, false);
                current.Clear();
            }

            int index = 0;
            while (index < text.Length)
            {
                char c = text[index];
                if (c == '\\' && index + 1 < text.Length)
                {
                    char next = text[index + 1];
                    if (IsEscapable(next))
                    {
                        current.Append(next);
                        index += 2;
                        continue;
                    }
                    current.Append(c);
                    index++;
                    continue;
                }
                if (c == '`')
                {
                    int run = 1;
                    while (index + run < text.Length && text[index + run] == '`') run++;
                    int close = FindClosingBackticks(text, index + run, run);
                    if (close >= 0)
                    {
                        Flush();
                        string code = text.Substring(index + run, close - index - run);
                        if (code.Length > 0) AddSpan(code, bold, italic, true);
                        index = close + run;
                        continue;
                    }
                    current.Append(text, index, run);
                    index += run;
                    continue;
                }
                if (c == '*' || c == '_')
                {
                    int run = 1;
                    while (index + run < text.Length && text[index + run] == c) run++;
                    if (c == '_' && !UnderscoreBoundary(text, index, run))
                    {
                        current.Append(text, index, run);
                        index += run;
                        continue;
                    }
                    if (run >= 3)
                    {
                        string triple = new string(c, 3);
                        bool active = bold || italic;
                        if (active || text.IndexOf(triple, index + 3, StringComparison.Ordinal) >= 0)
                        {
                            Flush();
                            bold = !bold;
                            italic = !italic;
                            index += 3;
                            continue;
                        }
                        run = 2;
                    }
                    if (run >= 2)
                    {
                        string delim = c == '*' ? "**" : "__";
                        if (!bold && text.IndexOf(delim, index + 2, StringComparison.Ordinal) < 0)
                        {
                            current.Append(text, index, run);
                            index += run;
                            continue;
                        }
                        Flush();
                        bold = !bold;
                        index += 2;
                        continue;
                    }
                    if (!italic && FindSingleClose(text, index + 1, c) < 0)
                    {
                        current.Append(c);
                        index++;
                        continue;
                    }
                    Flush();
                    italic = !italic;
                    index++;
                    continue;
                }
                current.Append(c);
                index++;
            }
            Flush();
            if (spans.Count == 0) spans.Add(new GuideSpan { Text = text });
            return spans;
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c);

        private static bool IsEscapable(char c) =>
            (c >= '!' && c <= '/') || (c >= ':' && c <= '@') || (c >= '[' && c <= '`') ||
            (c >= '{' && c <= '~');

        private static int FindClosingBackticks(string text, int start, int run)
        {
            int i = start;
            while (i < text.Length)
            {
                int next = text.IndexOf('`', i);
                if (next < 0) return -1;
                int r = 1;
                while (next + r < text.Length && text[next + r] == '`') r++;
                if (r == run) return next;
                i = next + r;
            }
            return -1;
        }

        private static double Advance(Context ctx, string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            var ext = ctx.TextExtents(text);
            return ext.XAdvance > 0 ? ext.XAdvance : ext.Width;
        }

        private static double AdvanceRange(Context ctx, string text, int start, int length)
        {
            if (length <= 0) return 0;
            var ext = ctx.TextExtents(text.Substring(start, length));
            return ext.XAdvance > 0 ? ext.XAdvance : ext.Width;
        }

        private static List<int> CodePointBounds(string text)
        {
            var bounds = new List<int>();
            for (int i = 0; i < text.Length;)
            {
                bounds.Add(i);
                i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length &&
                     char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            }
            bounds.Add(text.Length);
            return bounds;
        }

        private static double RowAscent(Context ctx, bool heading, double fontSize)
        {
            SelectSpanFont(ctx, heading, false, false, false, GuiElement.scaled(fontSize));
            return ctx.FontExtents.Ascent;
        }

        private static bool UnderscoreBoundary(string text, int index, int run)
        {
            char before = index > 0 ? text[index - 1] : ' ';
            char after = index + run < text.Length ? text[index + run] : ' ';
            return !IsWordChar(before) || !IsWordChar(after);
        }

        private static int FindSingleClose(string text, int start, char c)
        {
            for (int i = start; i < text.Length; i++)
            {
                if (text[i] == '\\') { i++; continue; }
                if (text[i] != c) continue;
                bool prevSame = i > start && text[i - 1] == c;
                bool nextSame = i + 1 < text.Length && text[i + 1] == c;
                if (!prevSame && !nextSame) return i;
            }
            return -1;
        }

        private static void LayoutMarkdown(Context ctx, List<GuideBlock> blocks, double maxWidth, double sc,
            List<GuideRow> rows, out double y)
        {
            rows.Clear();
            y = 0;
            if (blocks == null) return;
            foreach (var block in blocks)
            {
                if (block == null) continue;
                if (block.Kind == GuideBlockKind.Image) continue;
                if (block.Kind == GuideBlockKind.Heading)
                {
                    double fontSize = block.Level <= 1 ? 15 : 13;
                    double lineH = (block.Level <= 1 ? 20 : 17) * sc;
                    var spans = block.Spans.Count > 0
                        ? block.Spans : new List<GuideSpan> { new GuideSpan { Text = "" } };
                    LayoutSpans(ctx, spans, maxWidth, 0, fontSize, lineH, true, sc, rows, ref y);
                    y += (block.Level <= 1 ? 8 : 5) * sc;
                }
                else if (block.Kind == GuideBlockKind.ListItem)
                {
                    double indent = (14 + Math.Min(3, Math.Max(0, block.Depth)) * 12) * sc;
                    string marker = string.IsNullOrEmpty(block.Marker) ? "•" : block.Marker;
                    UiFonts.Select(ctx, FontWeight.Normal);
                    ctx.SetFontSize(GuiElement.scaled(13));
                    double markerW = Advance(ctx, marker);
                    double contentX = indent + markerW + 5 * sc;
                    double contentW = Math.Max(40 * sc, maxWidth - contentX);
                    int startRow = rows.Count;
                    LayoutSpans(ctx, block.Spans, contentW, contentX, 13, 17 * sc, false, sc, rows, ref y);
                    if (rows.Count == startRow)
                    {
                        rows.Add(new GuideRow
                        {
                            X = contentX, Y = y, FontSize = 13, LineH = 17 * sc,
                            BaselineOffset = RowAscent(ctx, false, 13)
                        });
                        y += 17 * sc;
                    }
                    var first = rows[startRow];
                    first.Marker = marker;
                    first.MarkerX = indent;
                    y += 2 * sc;
                }
                else if (block.Kind == GuideBlockKind.Code)
                {
                    if (block.Spans.Count == 0)
                    {
                        y += 8 * sc;
                        continue;
                    }
                    LayoutSpans(ctx, block.Spans, maxWidth, 0, 13, 16 * sc, false, sc, rows, ref y);
                    y += 2 * sc;
                }
                else
                {
                    if (block.Spans.Count > 0)
                        LayoutSpans(ctx, block.Spans, maxWidth, 0, 13, 17 * sc, false, sc, rows, ref y);
                    y += 9 * sc;
                }
            }
        }

        private static void LayoutSpans(Context ctx, List<GuideSpan> spans, double maxWidth, double x0,
            double fontSize, double lineH, bool heading, double sc, List<GuideRow> rows, ref double y)
        {
            var words = Tokenize(spans);
            var current = new List<GuideSpan>();
            double lineW = 0;
            double cy = y;
            double size = GuiElement.scaled(fontSize);
            double ascent = RowAscent(ctx, heading, fontSize);

            void Append(string value, WordPiece piece)
            {
                if (string.IsNullOrEmpty(value)) return;
                if (current.Count > 0)
                {
                    var last = current[current.Count - 1];
                    if (!last.Accent && last.Bold == piece.Bold && last.Italic == piece.Italic &&
                        last.Code == piece.Code)
                    {
                        last.Text += value;
                        return;
                    }
                }
                current.Add(new GuideSpan
                {
                    Text = value, Bold = piece.Bold, Italic = piece.Italic, Code = piece.Code
                });
            }

            void Flush()
            {
                if (current.Count == 0) return;
                rows.Add(new GuideRow
                {
                    Runs = current, X = x0, Y = cy, FontSize = fontSize, LineH = lineH,
                    Heading = heading, BaselineOffset = ascent
                });
                current = new List<GuideSpan>();
                lineW = 0;
                cy += lineH;
            }

            foreach (var word in words)
            {
                SelectSpanFont(ctx, heading, word.Bold, word.Italic, word.Code, size);
                double wordW = Advance(ctx, word.Text);
                bool space = lineW > 0 && word.SpaceBefore;
                double spaceW = 0;
                if (space) spaceW = Advance(ctx, " ");
                if (lineW > 0 && lineW + (space ? spaceW : 0) + wordW > maxWidth)
                {
                    Flush();
                    space = false;
                }
                if (wordW > maxWidth)
                {
                    var bounds = CodePointBounds(word.Text);
                    int last = bounds.Count - 1;
                    int cursor = 0;
                    while (cursor < last)
                    {
                        SelectSpanFont(ctx, heading, word.Bold, word.Italic, word.Code, size);
                        double avail = maxWidth - lineW;
                        if (avail < 1) { Flush(); avail = maxWidth; }
                        int fit = cursor;
                        int fail = -1;
                        int step = 1;
                        while (cursor + step <= last)
                        {
                            int probe = Math.Min(last, cursor + step);
                            if (AdvanceRange(ctx, word.Text, bounds[cursor], bounds[probe] - bounds[cursor]) <= avail)
                            {
                                fit = probe;
                                if (probe == last) break;
                                step *= 2;
                            }
                            else
                            {
                                fail = probe;
                                break;
                            }
                        }
                        if (fit > cursor && fail > fit + 1)
                        {
                            int low = fit, high = fail;
                            while (low + 1 < high)
                            {
                                int mid = low + (high - low) / 2;
                                if (AdvanceRange(ctx, word.Text, bounds[cursor], bounds[mid] - bounds[cursor]) <= avail)
                                    low = mid;
                                else high = mid;
                            }
                            fit = low;
                        }
                        int next = fit > cursor ? fit : cursor + 1;
                        int charStart = bounds[cursor];
                        int charLen = bounds[next] - charStart;
                        Append(word.Text.Substring(charStart, charLen), word);
                        lineW += AdvanceRange(ctx, word.Text, charStart, charLen);
                        cursor = next;
                        if (cursor < last) Flush();
                    }
                    continue;
                }
                if (space)
                {
                    Append(" ", word);
                    lineW += spaceW;
                }
                Append(word.Text, word);
                lineW += wordW;
            }
            Flush();
            y = cy;
        }

        private static List<WordPiece> Tokenize(IReadOnlyList<GuideSpan> spans)
        {
            var words = new List<WordPiece>();
            if (spans == null) return words;
            bool pendingSpace = false;
            foreach (var span in spans)
            {
                if (span == null || string.IsNullOrEmpty(span.Text)) continue;
                string text = span.Text;
                int i = 0;
                while (i < text.Length)
                {
                    if (char.IsWhiteSpace(text[i]))
                    {
                        pendingSpace = true;
                        i++;
                        continue;
                    }
                    int start = i;
                    while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                    words.Add(new WordPiece
                    {
                        Text = text.Substring(start, i - start),
                        Bold = span.Bold, Italic = span.Italic, Code = span.Code, Accent = span.Accent,
                        SpaceBefore = pendingSpace && words.Count > 0
                    });
                    pendingSpace = false;
                }
            }
            return words;
        }

        private static void SelectSpanFont(Context ctx, bool heading, bool bold, bool italic, bool code, double size)
        {
            if (heading) UiFonts.SelectMono(ctx, FontWeight.Bold);
            else UiFonts.Select(ctx, code, bold ? FontWeight.Bold : FontWeight.Normal,
                italic ? FontSlant.Italic : FontSlant.Normal);
            ctx.SetFontSize(size);
        }

        /// <summary>Flattened visible lines of the last guide layout for a key; empty when not laid out yet.</summary>
        internal static List<string> VisibleLines(string key)
        {
            var lines = new List<string>();
            if (!States.TryGetValue(key ?? "", out var state)) return lines;
            foreach (var row in state.Rows)
            {
                var sb = new System.Text.StringBuilder();
                if (!string.IsNullOrEmpty(row.Marker)) sb.Append(row.Marker).Append(' ');
                foreach (var run in row.Runs) sb.Append(run.Text);
                string line = sb.ToString().Trim();
                if (line.Length > 0) lines.Add(line);
            }
            return lines;
        }

        /// <summary>Styled runs of the last guide layout for a key; empty when not laid out yet.</summary>
        internal static List<(string Text, bool Bold, bool Italic, bool Code, bool Heading)> VisibleRuns(string key)
        {
            var runs = new List<(string, bool, bool, bool, bool)>();
            if (!States.TryGetValue(key ?? "", out var state)) return runs;
            foreach (var row in state.Rows)
                foreach (var run in row.Runs)
                    if (run != null && !string.IsNullOrEmpty(run.Text))
                        runs.Add((run.Text, run.Bold, run.Italic, run.Code, row.Heading));
            return runs;
        }

        /// <summary>Localized caption of the standalone guide image in the last layout for a key.</summary>
        internal static string VisibleCaption(string key) =>
            States.TryGetValue(key ?? "", out var state) ? state.Caption ?? "" : "";

        private static void DrawCaption(Context ctx, ElementBounds bounds, string text)
        {
            var sc = GuiElement.scaled(1);
            ctx.Save();
            ctx.Rectangle(bounds.drawX, bounds.drawY, bounds.InnerWidth, bounds.InnerHeight);
            ctx.Clip();
            UiFonts.Select(ctx, FontWeight.Normal);
            ctx.SetFontSize(GuiElement.scaled(11));
            VoxelTheme.SetColor(ctx, 139, 228, 197, 0.92);
            var lines = WrapLines(ctx, text, bounds.InnerWidth);
            int maxLines = Math.Max(1, (int)Math.Floor(bounds.InnerHeight / (14 * sc)));
            int shown = Math.Min(lines.Count, maxLines);
            for (int i = 0; i < shown; i++)
            {
                string line = lines[i];
                if (i == shown - 1 && lines.Count > shown)
                {
                    while (line.Length > 1 && ctx.TextExtents(line + "…").Width > bounds.InnerWidth)
                        line = line.Substring(0, line.Length - 1);
                    line += "…";
                }
                var ext = ctx.TextExtents(line);
                ctx.MoveTo(bounds.drawX + Math.Max(0, (bounds.InnerWidth - ext.Width) * 0.5) - ext.XBearing,
                    bounds.drawY + i * 14 * sc - ext.YBearing);
                ctx.ShowText(line);
            }
            ctx.Restore();
        }

        private static void DrawText(Context ctx, string text, double x, double top)
        {
            if (string.IsNullOrEmpty(text)) return;
            var ext = ctx.TextExtents(text);
            ctx.MoveTo(x - ext.XBearing, top - ext.YBearing);
            ctx.ShowText(text);
        }

        private static string FitText(Context ctx, string text, double maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (ctx.TextExtents(text).Width <= maxWidth) return text;
            string cut = text;
            while (cut.Length > 1 && ctx.TextExtents(cut + "…").Width > maxWidth)
                cut = cut.Substring(0, cut.Length - 1);
            return cut + "…";
        }

        private static List<string> WrapLines(Context ctx, string text, double maxWidth)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(text)) return lines;
            foreach (var raw in text.Split('\n'))
            {
                string line = "";
                foreach (var word in raw.Split(' '))
                {
                    if (line.Length > 0)
                    {
                        string cand = line + " " + word;
                        if (ctx.TextExtents(cand).Width <= maxWidth)
                        {
                            line = cand;
                            continue;
                        }
                        lines.Add(line);
                        line = "";
                    }
                    if (ctx.TextExtents(word).Width <= maxWidth)
                    {
                        line = word;
                        continue;
                    }
                    foreach (char ch in word)
                    {
                        string part = line + ch;
                        if (line.Length > 0 && ctx.TextExtents(part).Width > maxWidth)
                        {
                            lines.Add(line);
                            line = ch.ToString();
                        }
                        else line = part;
                    }
                }
                if (line.Length > 0) lines.Add(line);
            }
            return lines;
        }
    }
}
