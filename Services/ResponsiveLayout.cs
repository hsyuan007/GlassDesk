using GlassDesk.Models;

namespace GlassDesk.Services;

/// <summary>
/// PS4 / PS5 透明横条画廊的像素级零误差几何指标：
/// 完全由「图标卡片边长（48 ~ 160 px）」与「单页显示图标个数挡位（自动或 3~12 个）」精确推导框体长宽，
/// 将外光环 Padding 与 BorderThickness 完整纳入节距，保证首张到最后一张 0.00px 误差、绝不露半张卡！
/// </summary>
public readonly record struct ConsoleStripMetrics(
    double WindowLeft,
    double WindowTop,
    double WindowWidth,
    double WindowHeight,
    double HeaderHeight,
    double BaseCardWidth,
    double BaseCardHeight,
    double OuterRingPad,
    double OuterRingBorder,
    double IconSize,
    double CardCornerRadius,
    double CardGap,
    double FocusScale,
    double TopPad,
    double BottomPad,
    double SidePad,
    double TitleFontSize,
    int VisibleCardCount,
    int MaxFitCardCount)
{
    /// <summary>
    /// 卡片外盒真实完整宽度（含内部圆角卡 + 外圈呼吸缝 Padding + 外圈描边 BorderThickness，精确到 1px）。
    /// </summary>
    public double OuterCardWidth => BaseCardWidth + (OuterRingPad + OuterRingBorder) * 2.0;

    /// <summary>
    /// 卡片外盒真实完整高度（含内部圆角卡 + 外圈呼吸缝 Padding + 外圈描边 BorderThickness，精确到 1px）。
    /// </summary>
    public double OuterCardHeight => BaseCardHeight + (OuterRingPad + OuterRingBorder) * 2.0;

    /// <summary>
    /// 相邻两张卡片中心的精确整数节距（逻辑像素）。
    /// </summary>
    public double CardPitch => OuterCardWidth + CardGap;

    /// <summary>
    /// ScrollViewer 内部完整展示 VisibleCardCount 张卡片所需的精确净视口宽度（误差 0.00px）。
    /// </summary>
    public double ExactViewportWidth => SidePad * 2.0 + VisibleCardCount * CardPitch - CardGap;

    /// <summary>
    /// 完整容纳放大态卡片与下方焦点应用名称所需的最小窗口高度（保证底部圆角与名称永不被削切）。
    /// </summary>
    public double RequiredWindowHeight => Math.Ceiling(HeaderHeight + TopPad + OuterCardHeight + BottomPad + 4.0);
}

/// <summary>
/// 桌面收纳盒在不同分辨率屏幕下的允许拖拽尺寸边界（供常规 tabbed / dual / quad 盒使用）。
/// </summary>
public readonly record struct FenceSizeBounds(double MinWidth, double MaxWidth, double MinHeight, double MaxHeight);

/// <summary>
/// 多分辨率 / 异构比例屏幕（720P 笔记本 ~ 1080P ~ 2K ~ 4K ~ 21:9 带鱼屏 ~ 竖屏副屏）统一自适应排版引擎。
/// 所有算法均为纯函数，零 Win32/WPF 耦合，便于 100% 单元测试覆盖所有分辨率。
/// </summary>
public static class ResponsiveLayout
{
    /// <summary>
    /// GlassBorder 左右/上下各占 1px BorderThickness，窗口外框总计多 2px。
    /// </summary>
    public const double WindowChromeBorderTotal = 2.0;

    /// <summary>
    /// 以主流桌面逻辑尺寸（1720×960，对应 2K@150% 与接近 1080P@100%）为 1.0 基准，计算当前屏幕的全局 UI 比例因子。
    /// </summary>
    public static double ComputeUiScale(double workWidth, double workHeight)
    {
        double w = Math.Max(640, workWidth);
        double h = Math.Max(480, workHeight);
        double scaleW = w / 1720.0;
        double scaleH = h / 960.0;
        return Math.Clamp(Math.Min(scaleW, scaleH), 0.72, 1.45);
    }

    /// <summary>
    /// 按当前所在显示器的真实逻辑宽高计算常规收纳盒允许拖拽缩放的安全边界。
    /// </summary>
    public static FenceSizeBounds ComputeMaxFenceBounds(double screenLogicalW, double screenLogicalH, bool isConsoleStrip)
    {
        double w = Math.Max(640, screenLogicalW);
        double h = Math.Max(480, screenLogicalH);

        double maxW = Math.Max(520, Math.Round(w - 24));
        double maxH = Math.Max(260, Math.Round(h - 76));
        double minW = isConsoleStrip ? Math.Min(maxW, Math.Round(Math.Clamp(w * 0.24, 300, 420))) : 260;
        double minH = isConsoleStrip ? 148 : 180;
        return new FenceSizeBounds(minW, maxW, minH, maxH);
    }

    /// <summary>
    /// 计算控制中心窗口在当前屏幕上的安全初始尺寸，避免 1366×768 或 1080P@150% 笔记本底部被遮挡。
    /// </summary>
    public static (double Width, double Height) ComputeSettingsWindowSize(double workWidth, double workHeight)
    {
        double w = Math.Max(640, workWidth);
        double h = Math.Max(480, workHeight);
        double targetW = Math.Round(Math.Clamp(w * 0.50, 680, 820));
        double targetH = Math.Round(Math.Clamp(h * 0.68, 500, 640));
        targetW = Math.Min(targetW, Math.Max(620, w - 32));
        targetH = Math.Min(targetH, Math.Max(460, h - 72));
        return (targetW, targetH);
    }

    /// <summary>
    /// 主机级整卡吸附滚轮滚动计算：
    /// 每次滚轮停稳后，偏移坐标严格对齐到整数张卡片起跑线（k * cardPitch），
    /// 末页精准对齐 (totalItems - visibleCards) * cardPitch，首尾 0.00px 误差、绝不切最后一张卡！
    /// </summary>
    public static double ComputeSnappedWheelScrollTarget(
        double currentTargetX,
        int wheelDelta,
        double cardPitch,
        int totalItems,
        int visibleCards,
        double scrollableWidth)
    {
        if (scrollableWidth <= 1.0 || wheelDelta == 0 || cardPitch <= 1.0) return 0.0;

        int vis = Math.Max(1, visibleCards);
        int maxCardIndex = totalItems > vis ? (totalItems - vis) : (int)Math.Round(scrollableWidth / cardPitch);
        if (maxCardIndex <= 0) return 0.0;

        int curIndex = (int)Math.Round(currentTargetX / cardPitch);
        int stepCards = vis >= 6 ? 2 : 1;
        int dir = -Math.Sign(wheelDelta);
        int nextIndex = Math.Clamp(curIndex + dir * stepCards, 0, maxCardIndex);
        return Math.Clamp(nextIndex * cardPitch, 0.0, scrollableWidth);
    }

    /// <summary>
    /// 根据「放开限制的图标卡片边长（48 ~ 160 px）」与「单页显示图标个数挡位（0=自动，或 3~12 整挡）」
    /// 自动精确计算 PS4 / PS5 透明横条的像素级零误差长宽！
    /// autoWidthFraction 用于「四条全拆开」自动挡位下按半屏左右对称排布，避开壁纸中心立绘。
    /// </summary>
    public static ConsoleStripMetrics ComputeConsoleStripMetrics(
        bool isPs5,
        double workWidth,
        double workHeight,
        double stripIconPx = 84.0,
        int visibleCountSetting = 0,
        bool showCardNames = false,
        double autoWidthFraction = 1.0,
        double headerFontPx = 20.0,
        double appNameFontPx = 15.0)
    {
        double w = Math.Max(640, workWidth);
        double h = Math.Max(480, workHeight);
        double uiScale = ComputeUiScale(w, h);

        double clampedHeaderFont = Math.Clamp(headerFontPx, 14.0, 34.0);
        double clampedAppFont = Math.Clamp(appNameFontPx, 11.0, 28.0);
        double headerH = Math.Ceiling(Math.Max(44.0, clampedHeaderFont + 24.0));
        double outerRingPad = isPs5 ? 4.0 : 2.0;
        double outerRingBorder = isPs5 ? 3.0 : 0.0; // PS5 升级 3px 醒目流光外环，精确纳入节距 0.00px 误差
        double focusScale = isPs5 ? 1.34 : 1.38; // 更醒目的主机级主角放大阶跃

        // 放开图标大小限制（48 ~ 160 px），仅在超矮屏幕（如 720P）或四条两行模式下做安全夹紧防越屏底
        double availScreenH = autoWidthFraction < 0.7 ? (h - 140.0) * 0.52 : (h - 140.0);
        double maxCardByScreenH = Math.Floor(((availScreenH - headerH) - (clampedAppFont + 28.0)) / (focusScale * (showCardNames ? 1.14 : 1.0)) - (outerRingPad + outerRingBorder) * 2.0);
        double clampedBase = Math.Round(Math.Clamp(stripIconPx, 48.0, Math.Clamp(maxCardByScreenH, 60.0, 160.0)));
        // 保证偶数像素，缩放中心对称零半像素发虚
        if (((int)clampedBase & 1) == 1) clampedBase += 1.0;

        double baseCard = clampedBase;
        double cardH = showCardNames ? Math.Round(baseCard * 1.14) : baseCard;
        double outerW = baseCard + (outerRingPad + outerRingBorder) * 2.0;
        double outerH = cardH + (outerRingPad + outerRingBorder) * 2.0;

        // 强制卡片间距为偶数（10 ~ 22 px），确保 halfGap 永远是精确整数、零亚像素累计误差
        int rawGap = (int)Math.Round(Math.Clamp(baseCard * 0.145, 10.0, 22.0));
        double cardGap = (rawGap & 1) == 1 ? rawGap + 1 : rawGap;
        double pitch = outerW + cardGap;

        double iconSide = Math.Round(baseCard * (isPs5 ? 0.62 : 0.60));
        double cornerRadius = Math.Round(Math.Clamp(baseCard * (isPs5 ? 0.24 : 0.20), 12.0, 32.0));
        double titleFont = Math.Round(clampedAppFont, 1);
        double titleBandH = Math.Ceiling(titleFont + 22.0);

        // 零裁剪四向留白（全部取精确整数，充分保护首尾卡聚焦光环与下方标题带）
        double extraH = outerH * (focusScale - 1.0);
        double extraW = outerW * (focusScale - 1.0);
        double topPad = Math.Ceiling(extraH * (isPs5 ? 0.30 : 0.16)) + 12.0;
        double bottomPad = Math.Ceiling(extraH * 0.92) + titleBandH + 6.0;
        double sidePad = Math.Ceiling(extraW * 0.65) + 14.0;

        // 计算当前屏幕宽度最多可完整容纳多少张整卡（含两侧 SidePad 与 2px 窗口边）
        double maxAllowedWinW = Math.Max(320.0, w - 32.0);
        double maxAllowedVpW = maxAllowedWinW - WindowChromeBorderTotal;
        int maxFitCols = Math.Max(2, (int)Math.Floor((maxAllowedVpW - sidePad * 2.0 + cardGap) / pitch));

        int visCols;
        if (visibleCountSetting > 0)
        {
            // 用户手动选定挡位（如 4/5/6/8/10 个），仅受屏幕物理宽度上限保护
            visCols = Math.Clamp(visibleCountSetting, 2, maxFitCols);
        }
        else if (autoWidthFraction < 0.7)
        {
            // 四条全拆开自动挡位：每条优雅约束在半屏内，让左右两列中间留出宽阔纯净立绘视野绝不互相重叠
            double halfVpW = Math.Max(240.0, w * autoWidthFraction - WindowChromeBorderTotal);
            int autoHalfCols = (int)Math.Floor((halfVpW - sidePad * 2.0 + cardGap) / pitch);
            visCols = Math.Clamp(autoHalfCols, 2, Math.Min(5, maxFitCols));
        }
        else
        {
            // 单条自动适配挡位：按当前屏幕黄金比例宽度选择最舒适的整卡个数（带鱼屏受长宽比限幅不变面条）
            double goldenVpW = Math.Min(maxAllowedVpW, Math.Min(w * (isPs5 ? 0.68 : 0.74), h * (isPs5 ? 1.54 : 1.68)));
            int autoCols = (int)Math.Floor((goldenVpW - sidePad * 2.0 + cardGap) / pitch);
            visCols = Math.Clamp(autoCols, Math.Min(3, maxFitCols), maxFitCols);
        }

        // 关键零误差公式：ExactViewportWidth = SidePad*2 + visCols*Pitch - CardGap，再加 2px GlassBorder 外框
        double exactVpW = sidePad * 2.0 + visCols * pitch - cardGap;
        double winW = exactVpW + WindowChromeBorderTotal;
        double winH = Math.Ceiling(headerH + topPad + outerH + bottomPad + WindowChromeBorderTotal + 2.0);
        winH = Math.Clamp(winH, 156.0, Math.Max(156.0, h - 84.0));

        // 默认开箱极简流光横条靠屏幕左上黄金视觉带起排（留出中央与右侧 80%+ 绝美壁纸立绘），窄屏时自动安全居中
        double winLeft = isPs5
            ? Math.Max(18.0, Math.Round(Math.Min(w * 0.025, Math.Max(18.0, (w - winW) * 0.5))))
            : Math.Max(16.0, Math.Round((w - winW) * 0.5));
        double winTop = isPs5
            ? Math.Clamp(Math.Round(h * 0.058), 28.0, Math.Max(28.0, h - winH - 92.0))
            : Math.Clamp(Math.Round(h * 0.14), 44.0, Math.Max(44.0, h - winH - 92.0));

        return new ConsoleStripMetrics(
            WindowLeft: winLeft,
            WindowTop: winTop,
            WindowWidth: winW,
            WindowHeight: winH,
            HeaderHeight: headerH,
            BaseCardWidth: baseCard,
            BaseCardHeight: cardH,
            OuterRingPad: outerRingPad,
            OuterRingBorder: outerRingBorder,
            IconSize: iconSide,
            CardCornerRadius: cornerRadius,
            CardGap: cardGap,
            FocusScale: focusScale,
            TopPad: topPad,
            BottomPad: bottomPad,
            SidePad: sidePad,
            TitleFontSize: titleFont,
            VisibleCardCount: visCols,
            MaxFitCardCount: maxFitCols);
    }

    /// <summary>
    /// 按屏幕分辨率与所选布局模式，生成所有分区盒的黄金比例默认坐标与尺寸（覆盖 tabbed / dual / quad / ps4strip / ps5strip）。
    /// </summary>
    public static List<FenceConfig> BuildFencesForLayout(
        string layoutMode,
        double workWidth,
        double workHeight,
        double userIconSize = 38.0,
        bool showCardNames = false,
        double stripIconPx = 84.0,
        int stripVisibleCount = 0,
        double stripHeaderFontPx = 20.0,
        double stripAppNameFontPx = 15.0,
        IReadOnlyList<CategoryDef>? categories = null)
    {
        var activeCats = (categories != null && categories.Count > 0)
            ? categories.ToList()
            : ConfigStore.DefaultCategories();
        var catIds = activeCats.Select(c => c.Id).ToList();
        string primaryCatId = catIds[0];

        double w = Math.Max(640, workWidth);
        double h = Math.Max(480, workHeight);
        double uiScale = ComputeUiScale(w, h);
        double sideMargin = Math.Round(Math.Clamp(28 * uiScale, 16, 40));
        double topMargin = Math.Round(Math.Clamp(50 * uiScale, 32, 68));
        double dockReserve = Math.Round(Math.Clamp(78 * uiScale, 68, 108));
        double usableH = Math.Max(300, h - topMargin - dockReserve);

        double tileW = Math.Max(80, Math.Clamp(userIconSize, 30, 52) + 44);
        int cols = w < 1260 ? 4 : (w >= 2300 ? 6 : 5);
        double idealBoxW = cols * (tileW + 2) + 34;
        double maxHalfBoxW = Math.Max(280, Math.Floor((w - sideMargin * 2 - 40) * 0.5));
        double singleBoxW = Math.Clamp(Math.Round(idealBoxW), 320, Math.Min(600, w - sideMargin * 2));
        double pairBoxW = Math.Clamp(Math.Round(idealBoxW), 280, Math.Min(540, maxHalfBoxW));

        string mode = (layoutMode ?? "tabbed").Trim().ToLowerInvariant();
        if (mode == "quadstrip")
        {
            // 多条全拆开：按用户真实分类数量（最多取前 4~6 类）拆分为各自独立的透明圆角横条，
            // 默认对称分布留出中央大片纯净壁纸且可任意自由拖拽！
            var stripCats = activeCats.Take(4).ToList();
            double quadAutoFrac = w < 1160 ? 0.92 : 0.45;
            var m = ComputeConsoleStripMetrics(
                isPs5: true,
                workWidth: w,
                workHeight: h,
                stripIconPx: stripIconPx,
                visibleCountSetting: stripVisibleCount,
                showCardNames: showCardNames,
                autoWidthFraction: quadAutoFrac,
                headerFontPx: stripHeaderFontPx,
                appNameFontPx: stripAppNameFontPx);

            double marginX = Math.Round(Math.Clamp(22.0 * uiScale, 14.0, 32.0));
            double startY = Math.Round(Math.Clamp(44.0 * uiScale, 28.0, 58.0));
            double gapY = Math.Round(Math.Clamp(18.0 * uiScale, 12.0, 26.0));
            bool twoColumns = (m.WindowWidth * 2.0 + marginX * 2.0 + 20.0) <= w;

            double leftColX = marginX;
            double rightColX = Math.Max(marginX, w - marginX - m.WindowWidth);
            double row1Y = startY;
            double maxRow2Y = Math.Max(row1Y + 24.0, h - dockReserve - m.WindowHeight);
            double row2Y = Math.Min(row1Y + m.WindowHeight + gapY, maxRow2Y);

            var result = new List<FenceConfig>(stripCats.Count);
            if (!twoColumns)
            {
                double centerX = Math.Max(12.0, Math.Round((w - m.WindowWidth) * 0.5));
                int div = Math.Max(1, stripCats.Count - 1);
                double stepY = Math.Max(52.0, Math.Floor((Math.Max(200.0, h - dockReserve - startY - m.WindowHeight)) / div));
                stepY = Math.Min(stepY, m.WindowHeight + gapY);
                for (int i = 0; i < stripCats.Count; i++)
                {
                    var c = stripCats[i];
                    result.Add(new FenceConfig
                    {
                        Id = "strip_" + c.Id,
                        Title = c.Title,
                        Icon = c.Icon,
                        Left = centerX,
                        Top = startY + stepY * i,
                        Width = m.WindowWidth,
                        Height = m.WindowHeight,
                        AccentHex = c.AccentHex,
                        TabCategories = [c.Id],
                        ActiveCategory = c.Id,
                    });
                }
                return result;
            }

            (double X, double Y)[] slots =
            [
                (leftColX, row1Y),
                (leftColX, row2Y),
                (rightColX, row1Y),
                (rightColX, row2Y),
            ];
            for (int i = 0; i < stripCats.Count; i++)
            {
                var c = stripCats[i];
                var (x, y) = slots[Math.Min(i, slots.Length - 1)];
                result.Add(new FenceConfig
                {
                    Id = "strip_" + c.Id,
                    Title = c.Title,
                    Icon = c.Icon,
                    Left = x,
                    Top = y,
                    Width = m.WindowWidth,
                    Height = m.WindowHeight,
                    AccentHex = c.AccentHex,
                    TabCategories = [c.Id],
                    ActiveCategory = c.Id,
                });
            }
            return result;
        }

        if (mode == "ps5strip" || mode == "ps4strip")
        {
            bool isPs5 = mode == "ps5strip";
            var m = ComputeConsoleStripMetrics(
                isPs5, w, h, stripIconPx, stripVisibleCount, showCardNames,
                autoWidthFraction: 1.0, headerFontPx: stripHeaderFontPx, appNameFontPx: stripAppNameFontPx);
            return
            [
                new FenceConfig
                {
                    Id = isPs5 ? "ps5_strip" : "ps4_strip",
                    Title = isPs5 ? "极简流光横条" : "经典画廊横条",
                    Icon = activeCats[0].Icon,
                    Left = m.WindowLeft,
                    Top = m.WindowTop,
                    Width = m.WindowWidth,
                    Height = m.WindowHeight,
                    AccentHex = isPs5 ? "#9AC8FF" : "#7BB8FF",
                    TabCategories = catIds,
                    ActiveCategory = primaryCatId,
                },
            ];
        }

        if (mode == "dual")
        {
            double clockAvoid = Math.Round(Math.Clamp(142 * uiScale, 96, 168));
            double leftTop = topMargin + clockAvoid;
            double leftH = Math.Clamp(Math.Round(usableH * 0.56), 240, Math.Max(240, h - leftTop - dockReserve));
            double rightH = Math.Clamp(Math.Round(usableH * 0.62), 280, Math.Max(280, usableH));
            double rightLeft = Math.Max(sideMargin + pairBoxW + 24, w - sideMargin - pairBoxW);

            int splitAt = Math.Max(1, (catIds.Count + 1) / 2);
            var leftTabs = catIds.Take(splitAt).ToList();
            var rightTabs = catIds.Skip(splitAt).ToList();
            if (rightTabs.Count == 0) rightTabs = [catIds[^1]];

            return
            [
                new FenceConfig
                {
                    Id = "left_hub",
                    Title = "主分区",
                    Icon = activeCats[0].Icon,
                    Left = sideMargin,
                    Top = leftTop,
                    Width = pairBoxW,
                    Height = leftH,
                    AccentHex = "#6CA8FF",
                    TabCategories = leftTabs,
                    ActiveCategory = leftTabs[0],
                },
                new FenceConfig
                {
                    Id = "right_hub",
                    Title = "扩展分区",
                    Icon = activeCats[Math.Min(splitAt, activeCats.Count - 1)].Icon,
                    Left = rightLeft,
                    Top = topMargin,
                    Width = pairBoxW,
                    Height = rightH,
                    AccentHex = "#B985FF",
                    TabCategories = rightTabs,
                    ActiveCategory = rightTabs[0],
                },
            ];
        }

        if (mode == "quad")
        {
            var quadCats = activeCats.Take(4).ToList();
            double rowGap = Math.Round(Math.Clamp(16 * uiScale, 10, 22));
            double rowH = Math.Clamp(Math.Floor((usableH - rowGap) * 0.5), 190, 466);
            double rightLeft = Math.Max(sideMargin + pairBoxW + 24, w - sideMargin - pairBoxW);
            double row2Top = topMargin + rowH + rowGap;

            (double X, double Y)[] pos =
            [
                (sideMargin, topMargin),
                (sideMargin, row2Top),
                (rightLeft, topMargin),
                (rightLeft, row2Top),
            ];
            var list = new List<FenceConfig>(quadCats.Count);
            for (int i = 0; i < quadCats.Count; i++)
            {
                var c = quadCats[i];
                var (x, y) = pos[Math.Min(i, pos.Length - 1)];
                list.Add(new FenceConfig
                {
                    Id = c.Id,
                    Title = c.Title,
                    Icon = c.Icon,
                    Left = x,
                    Top = y,
                    Width = pairBoxW,
                    Height = rowH,
                    AccentHex = c.AccentHex,
                    TabCategories = [c.Id],
                    ActiveCategory = c.Id,
                });
            }
            return list;
        }

        // 默认：tabbed 右侧单盒多标签收纳柜（左半与中央壁纸留白赏图）
        double tabbedH = Math.Clamp(Math.Round(usableH * 0.60), 300, Math.Min(580, usableH));
        return
        [
            new FenceConfig
            {
                Id = "main_hub",
                Title = "桌面收纳",
                Icon = "grid",
                Left = Math.Max(sideMargin, w - sideMargin - singleBoxW),
                Top = topMargin,
                Width = singleBoxW,
                Height = tabbedH,
                AccentHex = "#9F8BFF",
                TabCategories = catIds,
                ActiveCategory = primaryCatId,
            },
        ];
    }
}
