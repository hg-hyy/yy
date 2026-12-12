// ═══════════════════════════════════════════════════════════════
// 14.vsdx.js —— 原生 VSDX 生成核心（前后端同源）
// 把 .mindflow.json 的 cells 映射为 Visio 原生形状，直接产出 .vsdx。
// 不依赖 draw.io / Visio：OPC(ZIP) + Visio 2012 命名空间的 XML 全部手工拼。
//
// 这个文件是**唯一**的 VSDX 实现：产品「导出 Visio」按钮直接调它，
// 技能的 scripts/lib/vsdx.mjs 只是把它读进 vm 再套一层 Node 壳。
// 两边必须同源 —— Visio 打开弹「修复」这类坑只会出现在包结构细节里，
// 两份实现各修各的迟早分叉。
//
// 单位约定：Visio 内部坐标一律是英寸（px / 96），Y 轴向上（画布 Y 向下，
// 落笔时按页高翻转）。忘了换算会得到放大 96 倍的图形。
// ═══════════════════════════════════════════════════════════════
(function () {
    "use strict";

    const NS_MAIN = "http://schemas.microsoft.com/office/visio/2012/main";
    const NS_REL = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    const PX_PER_IN = 96;
    // visio/document.xml（含 0~6 号样式表）整段内联：缺任何一张样式表，Visio 打开就弹「修复」。
    // 内联而不是放成旁路文件，是因为看图壳与技能渲染都跑在 file:// 下，fetch 拿不到旁路文件。
    const TEMPLATE_XML = "<?xml version='1.0' encoding='utf-8' ?>\r\n<VisioDocument xmlns='http://schemas.microsoft.com/office/visio/2012/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships' xml:space='preserve'><DocumentSettings TopPage='0' DefaultTextStyle='3' DefaultLineStyle='3' DefaultFillStyle='3' DefaultGuideStyle='4'><GlueSettings>9</GlueSettings><SnapSettings>65847</SnapSettings><SnapExtensions>34</SnapExtensions><SnapAngles/><DynamicGridEnabled>1</DynamicGridEnabled><ProtectStyles>0</ProtectStyles><ProtectShapes>0</ProtectShapes><ProtectMasters>0</ProtectMasters><ProtectBkgnds>0</ProtectBkgnds></DocumentSettings><Colors><ColorEntry IX='24' RGB='#7F7F7F'/><ColorEntry IX='25' RGB='#FFFFFF'/></Colors><FaceNames><FaceName NameU='SimSun' UnicodeRanges='515 680460288 6 0' CharSets='262145 0' Panose='2 1 6 0 3 1 1 1 1 1' Flags='421'/></FaceNames><StyleSheets><StyleSheet ID='0' NameU='No Style' IsCustomNameU='1' Name='无样式' IsCustomName='1'><Cell N='EnableLineProps' V='1'/><Cell N='EnableFillProps' V='1'/><Cell N='EnableTextProps' V='1'/><Cell N='HideForApply' V='0'/><Cell N='LineWeight' V='0.01041666666666667'/><Cell N='LineColor' V='0'/><Cell N='LinePattern' V='1'/><Cell N='Rounding' V='0'/><Cell N='EndArrowSize' V='2'/><Cell N='BeginArrow' V='0'/><Cell N='EndArrow' V='0'/><Cell N='LineCap' V='0'/><Cell N='BeginArrowSize' V='2'/><Cell N='LineColorTrans' V='0'/><Cell N='CompoundType' V='0'/><Cell N='FillForegnd' V='1'/><Cell N='FillBkgnd' V='0'/><Cell N='FillPattern' V='1'/><Cell N='ShdwForegnd' V='0'/><Cell N='ShdwPattern' V='0'/><Cell N='FillForegndTrans' V='0'/><Cell N='FillBkgndTrans' V='0'/><Cell N='ShdwForegndTrans' V='0'/><Cell N='ShapeShdwType' V='0'/><Cell N='ShapeShdwOffsetX' V='0'/><Cell N='ShapeShdwOffsetY' V='0'/><Cell N='ShapeShdwObliqueAngle' V='0'/><Cell N='ShapeShdwScaleFactor' V='1'/><Cell N='ShapeShdwBlur' V='0'/><Cell N='ShapeShdwShow' V='0'/><Cell N='LeftMargin' V='0'/><Cell N='RightMargin' V='0'/><Cell N='TopMargin' V='0'/><Cell N='BottomMargin' V='0'/><Cell N='VerticalAlign' V='1'/><Cell N='TextBkgnd' V='0'/><Cell N='DefaultTabStop' V='0.5905511811023622'/><Cell N='TextDirection' V='0'/><Cell N='TextBkgndTrans' V='0'/><Cell N='LockWidth' V='0'/><Cell N='LockHeight' V='0'/><Cell N='LockMoveX' V='0'/><Cell N='LockMoveY' V='0'/><Cell N='LockAspect' V='0'/><Cell N='LockDelete' V='0'/><Cell N='LockBegin' V='0'/><Cell N='LockEnd' V='0'/><Cell N='LockRotate' V='0'/><Cell N='LockCrop' V='0'/><Cell N='LockVtxEdit' V='0'/><Cell N='LockTextEdit' V='0'/><Cell N='LockFormat' V='0'/><Cell N='LockGroup' V='0'/><Cell N='LockCalcWH' V='0'/><Cell N='LockSelect' V='0'/><Cell N='LockCustProp' V='0'/><Cell N='LockFromGroupFormat' V='0'/><Cell N='LockThemeColors' V='0'/><Cell N='LockThemeEffects' V='0'/><Cell N='LockThemeConnectors' V='0'/><Cell N='LockThemeFonts' V='0'/><Cell N='LockThemeIndex' V='0'/><Cell N='LockReplace' V='0'/><Cell N='LockVariation' V='0'/><Cell N='NoObjHandles' V='0'/><Cell N='NonPrinting' V='0'/><Cell N='NoCtlHandles' V='0'/><Cell N='NoAlignBox' V='0'/><Cell N='UpdateAlignBox' V='0'/><Cell N='HideText' V='0'/><Cell N='DynFeedback' V='0'/><Cell N='GlueType' V='0'/><Cell N='WalkPreference' V='0'/><Cell N='BegTrigger' V='0' F='No Formula'/><Cell N='EndTrigger' V='0' F='No Formula'/><Cell N='ObjType' V='0'/><Cell N='Comment' V=''/><Cell N='IsDropSource' V='0'/><Cell N='NoLiveDynamics' V='0'/><Cell N='LocalizeMerge' V='0'/><Cell N='NoProofing' V='0'/><Cell N='Calendar' V='0'/><Cell N='LangID' V='zh-CN'/><Cell N='ShapeKeywords' V=''/><Cell N='DropOnPageScale' V='1'/><Cell N='TheData' V='0' F='No Formula'/><Cell N='TheText' V='0' F='No Formula'/><Cell N='EventDblClick' V='0' F='No Formula'/><Cell N='EventXFMod' V='0' F='No Formula'/><Cell N='EventDrop' V='0' F='No Formula'/><Cell N='EventMultiDrop' V='0' F='No Formula'/><Cell N='HelpTopic' V=''/><Cell N='Copyright' V=''/><Cell N='LayerMember' V=''/><Cell N='XRulerDensity' V='32'/><Cell N='YRulerDensity' V='32'/><Cell N='XRulerOrigin' V='0'/><Cell N='YRulerOrigin' V='0'/><Cell N='XGridDensity' V='8'/><Cell N='YGridDensity' V='8'/><Cell N='XGridSpacing' V='0'/><Cell N='YGridSpacing' V='0'/><Cell N='XGridOrigin' V='0'/><Cell N='YGridOrigin' V='0'/><Cell N='Gamma' V='1'/><Cell N='Contrast' V='0.5'/><Cell N='Brightness' V='0.5'/><Cell N='Sharpen' V='0'/><Cell N='Blur' V='0'/><Cell N='Denoise' V='0'/><Cell N='Transparency' V='0'/><Cell N='SelectMode' V='1'/><Cell N='DisplayMode' V='2'/><Cell N='IsDropTarget' V='0'/><Cell N='IsSnapTarget' V='1'/><Cell N='IsTextEditTarget' V='1'/><Cell N='DontMoveChildren' V='0'/><Cell N='ShapePermeableX' V='0'/><Cell N='ShapePermeableY' V='0'/><Cell N='ShapePermeablePlace' V='0'/><Cell N='Relationships' V='0'/><Cell N='ShapeFixedCode' V='0'/><Cell N='ShapePlowCode' V='0'/><Cell N='ShapeRouteStyle' V='0'/><Cell N='ShapePlaceStyle' V='0'/><Cell N='ConFixedCode' V='0'/><Cell N='ConLineJumpCode' V='0'/><Cell N='ConLineJumpStyle' V='0'/><Cell N='ConLineJumpDirX' V='0'/><Cell N='ConLineJumpDirY' V='0'/><Cell N='ShapePlaceFlip' V='0'/><Cell N='ConLineRouteExt' V='0'/><Cell N='ShapeSplit' V='0'/><Cell N='ShapeSplittable' V='0'/><Cell N='DisplayLevel' V='0'/><Cell N='ResizePage' V='0'/><Cell N='EnableGrid' V='0'/><Cell N='DynamicsOff' V='0'/><Cell N='CtrlAsInput' V='0'/><Cell N='AvoidPageBreaks' V='0'/><Cell N='PlaceStyle' V='0'/><Cell N='RouteStyle' V='0'/><Cell N='PlaceDepth' V='0'/><Cell N='PlowCode' V='0'/><Cell N='LineJumpCode' V='1'/><Cell N='LineJumpStyle' V='0'/><Cell N='PageLineJumpDirX' V='0'/><Cell N='PageLineJumpDirY' V='0'/><Cell N='LineToNodeX' V='0.09842519685039369'/><Cell N='LineToNodeY' V='0.09842519685039369'/><Cell N='BlockSizeX' V='0.1968503937007874'/><Cell N='BlockSizeY' V='0.1968503937007874'/><Cell N='AvenueSizeX' V='0.2952755905511811'/><Cell N='AvenueSizeY' V='0.2952755905511811'/><Cell N='LineToLineX' V='0.09842519685039369'/><Cell N='LineToLineY' V='0.09842519685039369'/><Cell N='LineJumpFactorX' V='0.66666666666667'/><Cell N='LineJumpFactorY' V='0.66666666666667'/><Cell N='LineAdjustFrom' V='0'/><Cell N='LineAdjustTo' V='0'/><Cell N='PlaceFlip' V='0'/><Cell N='LineRouteExt' V='0'/><Cell N='PageShapeSplit' V='0'/><Cell N='PageLeftMargin' V='0.25'/><Cell N='PageRightMargin' V='0.25'/><Cell N='PageTopMargin' V='0.25'/><Cell N='PageBottomMargin' V='0.25'/><Cell N='ScaleX' V='1'/><Cell N='ScaleY' V='1'/><Cell N='PagesX' V='1'/><Cell N='PagesY' V='1'/><Cell N='CenterX' V='0'/><Cell N='CenterY' V='0'/><Cell N='OnPage' V='0'/><Cell N='PrintGrid' V='0'/><Cell N='PrintPageOrientation' V='1'/><Cell N='PaperKind' V='9'/><Cell N='PaperSource' V='7'/><Cell N='QuickStyleLineColor' V='100'/><Cell N='QuickStyleFillColor' V='100'/><Cell N='QuickStyleShadowColor' V='100'/><Cell N='QuickStyleFontColor' V='100'/><Cell N='QuickStyleLineMatrix' V='100'/><Cell N='QuickStyleFillMatrix' V='100'/><Cell N='QuickStyleEffectsMatrix' V='100'/><Cell N='QuickStyleFontMatrix' V='100'/><Cell N='QuickStyleType' V='0'/><Cell N='QuickStyleVariation' V='0'/><Cell N='LineGradientDir' V='0'/><Cell N='LineGradientAngle' V='1.5707963267949'/><Cell N='FillGradientDir' V='0'/><Cell N='FillGradientAngle' V='1.5707963267949'/><Cell N='LineGradientEnabled' V='0'/><Cell N='FillGradientEnabled' V='0'/><Cell N='RotateGradientWithShape' V='1'/><Cell N='UseGroupGradient' V='0'/><Cell N='BevelTopType' V='0'/><Cell N='BevelTopWidth' V='0'/><Cell N='BevelTopHeight' V='0'/><Cell N='BevelBottomType' V='0'/><Cell N='BevelBottomWidth' V='0'/><Cell N='BevelBottomHeight' V='0'/><Cell N='BevelDepthColor' V='1'/><Cell N='BevelDepthSize' V='0'/><Cell N='BevelContourColor' V='0'/><Cell N='BevelContourSize' V='0'/><Cell N='BevelMaterialType' V='0'/><Cell N='BevelLightingType' V='0'/><Cell N='BevelLightingAngle' V='0'/><Cell N='RotationXAngle' V='0'/><Cell N='RotationYAngle' V='0'/><Cell N='RotationZAngle' V='0'/><Cell N='RotationType' V='0'/><Cell N='Perspective' V='0'/><Cell N='DistanceFromGround' V='0'/><Cell N='KeepTextFlat' V='0'/><Cell N='ReflectionTrans' V='0'/><Cell N='ReflectionSize' V='0'/><Cell N='ReflectionDist' V='0'/><Cell N='ReflectionBlur' V='0'/><Cell N='GlowColor' V='1'/><Cell N='GlowColorTrans' V='0'/><Cell N='GlowSize' V='0'/><Cell N='SoftEdgesSize' V='0'/><Cell N='SketchSeed' V='0'/><Cell N='SketchEnabled' V='0'/><Cell N='SketchAmount' V='5'/><Cell N='SketchLineWeight' V='0.04166666666666666' U='PT'/><Cell N='SketchLineChange' V='0.14'/><Cell N='SketchFillChange' V='0.1'/><Cell N='ColorSchemeIndex' V='0'/><Cell N='EffectSchemeIndex' V='0'/><Cell N='ConnectorSchemeIndex' V='0'/><Cell N='FontSchemeIndex' V='0'/><Cell N='ThemeIndex' V='0'/><Cell N='VariationColorIndex' V='0'/><Cell N='VariationStyleIndex' V='0'/><Cell N='EmbellishmentIndex' V='0'/><Cell N='ReplaceLockShapeData' V='0'/><Cell N='ReplaceLockText' V='0'/><Cell N='ReplaceLockFormat' V='0'/><Cell N='ReplaceCopyCells' V='0' U='BOOL' F='No Formula'/><Cell N='PageWidth' V='0' F='No Formula'/><Cell N='PageHeight' V='0' F='No Formula'/><Cell N='ShdwOffsetX' V='0' F='No Formula'/><Cell N='ShdwOffsetY' V='0' F='No Formula'/><Cell N='PageScale' V='0' U='MM' F='No Formula'/><Cell N='DrawingScale' V='0' U='MM' F='No Formula'/><Cell N='DrawingSizeType' V='0' F='No Formula'/><Cell N='DrawingScaleType' V='0' F='No Formula'/><Cell N='InhibitSnap' V='0' F='No Formula'/><Cell N='PageLockReplace' V='0' U='BOOL' F='No Formula'/><Cell N='PageLockDuplicate' V='0' U='BOOL' F='No Formula'/><Cell N='UIVisibility' V='0' F='No Formula'/><Cell N='ShdwType' V='0' F='No Formula'/><Cell N='ShdwObliqueAngle' V='0' F='No Formula'/><Cell N='ShdwScaleFactor' V='0' F='No Formula'/><Cell N='DrawingResizeType' V='0' F='No Formula'/><Section N='Character'><Row IX='0'><Cell N='Font' V='SimSun'/><Cell N='Color' V='0'/><Cell N='Style' V='0'/><Cell N='Case' V='0'/><Cell N='Pos' V='0'/><Cell N='FontScale' V='1'/><Cell N='Size' V='0.1666666666666667'/><Cell N='DblUnderline' V='0'/><Cell N='Overline' V='0'/><Cell N='Strikethru' V='0'/><Cell N='DoubleStrikethrough' V='0'/><Cell N='Letterspace' V='0'/><Cell N='ColorTrans' V='0'/><Cell N='AsianFont' V='SimSun'/><Cell N='ComplexScriptFont' V='0'/><Cell N='ComplexScriptSize' V='-1'/><Cell N='LangID' V='zh-CN'/></Row></Section><Section N='Paragraph'><Row IX='0'><Cell N='IndFirst' V='0'/><Cell N='IndLeft' V='0'/><Cell N='IndRight' V='0'/><Cell N='SpLine' V='-1.2'/><Cell N='SpBefore' V='0'/><Cell N='SpAfter' V='0'/><Cell N='HorzAlign' V='1'/><Cell N='Bullet' V='0'/><Cell N='BulletStr' V=''/><Cell N='BulletFont' V='0'/><Cell N='BulletFontSize' V='-1'/><Cell N='TextPosAfterBullet' V='0'/><Cell N='Flags' V='0'/></Row></Section><Section N='Tabs'><Row IX='0'/></Section><Section N='LineGradient'><Row IX='0'><Cell N='GradientStopColor' V='1'/><Cell N='GradientStopColorTrans' V='0'/><Cell N='GradientStopPosition' V='0'/></Row></Section><Section N='FillGradient'><Row IX='0'><Cell N='GradientStopColor' V='1'/><Cell N='GradientStopColorTrans' V='0'/><Cell N='GradientStopPosition' V='0'/></Row></Section></StyleSheet><StyleSheet ID='1' NameU='Text Only' IsCustomNameU='1' Name='纯文本' IsCustomName='1' LineStyle='3' FillStyle='3' TextStyle='3'><Cell N='EnableLineProps' V='1'/><Cell N='EnableFillProps' V='1'/><Cell N='EnableTextProps' V='1'/><Cell N='HideForApply' V='0'/><Cell N='LineWeight' V='Themed' F='Inh'/><Cell N='LineColor' V='Themed' F='Inh'/><Cell N='LinePattern' V='Themed' F='Inh'/><Cell N='Rounding' V='Themed' F='Inh'/><Cell N='EndArrowSize' V='2' F='Inh'/><Cell N='BeginArrow' V='0' F='Inh'/><Cell N='EndArrow' V='0' F='Inh'/><Cell N='LineCap' V='Themed' F='Inh'/><Cell N='BeginArrowSize' V='2' F='Inh'/><Cell N='LineColorTrans' V='Themed' F='Inh'/><Cell N='CompoundType' V='Themed' F='Inh'/><Cell N='FillForegnd' V='Themed' F='Inh'/><Cell N='FillBkgnd' V='Themed' F='Inh'/><Cell N='FillPattern' V='Themed' F='Inh'/><Cell N='ShdwForegnd' V='Themed' F='Inh'/><Cell N='ShdwPattern' V='Themed' F='Inh'/><Cell N='FillForegndTrans' V='Themed' F='Inh'/><Cell N='FillBkgndTrans' V='Themed' F='Inh'/><Cell N='ShdwForegndTrans' V='Themed' F='Inh'/><Cell N='ShapeShdwType' V='Themed' F='Inh'/><Cell N='ShapeShdwOffsetX' V='Themed' F='Inh'/><Cell N='ShapeShdwOffsetY' V='Themed' F='Inh'/><Cell N='ShapeShdwObliqueAngle' V='Themed' F='Inh'/><Cell N='ShapeShdwScaleFactor' V='Themed' F='Inh'/><Cell N='ShapeShdwBlur' V='Themed' F='Inh'/><Cell N='ShapeShdwShow' V='0' F='Inh'/><Cell N='LeftMargin' V='0'/><Cell N='RightMargin' V='0'/><Cell N='TopMargin' V='0'/><Cell N='BottomMargin' V='0'/><Cell N='VerticalAlign' V='0'/><Cell N='TextBkgnd' V='0'/><Cell N='DefaultTabStop' V='0.5905511811023622' F='Inh'/><Cell N='TextDirection' V='0' F='Inh'/><Cell N='TextBkgndTrans' V='0' F='Inh'/><Cell N='LineGradientDir' V='Themed' F='Inh'/><Cell N='LineGradientAngle' V='Themed' F='Inh'/><Cell N='FillGradientDir' V='Themed' F='Inh'/><Cell N='FillGradientAngle' V='Themed' F='Inh'/><Cell N='LineGradientEnabled' V='Themed' F='Inh'/><Cell N='FillGradientEnabled' V='Themed' F='Inh'/><Cell N='RotateGradientWithShape' V='Themed' F='Inh'/><Cell N='UseGroupGradient' V='Themed' F='Inh'/><Section N='Paragraph'><Row IX='0'><Cell N='IndFirst' V='0' F='Inh'/><Cell N='IndLeft' V='0' F='Inh'/><Cell N='IndRight' V='0' F='Inh'/><Cell N='SpLine' V='-1.2' F='Inh'/><Cell N='SpBefore' V='0' F='Inh'/><Cell N='SpAfter' V='0' F='Inh'/><Cell N='HorzAlign' V='0'/><Cell N='Bullet' V='0' F='Inh'/><Cell N='BulletStr' V='' F='Inh'/><Cell N='BulletFont' V='0' F='Inh'/><Cell N='BulletFontSize' V='-1' F='Inh'/><Cell N='TextPosAfterBullet' V='0' F='Inh'/><Cell N='Flags' V='0' F='Inh'/></Row></Section></StyleSheet><StyleSheet ID='2' NameU='None' IsCustomNameU='1' Name='无' IsCustomName='1' LineStyle='3' FillStyle='3' TextStyle='3'><Cell N='EnableLineProps' V='1'/><Cell N='EnableFillProps' V='1'/><Cell N='EnableTextProps' V='1'/><Cell N='HideForApply' V='0'/><Cell N='LineWeight' V='Themed' F='Inh'/><Cell N='LineColor' V='Themed' F='Inh'/><Cell N='LinePattern' V='0'/><Cell N='Rounding' V='Themed' F='Inh'/><Cell N='EndArrowSize' V='2' F='Inh'/><Cell N='BeginArrow' V='0' F='Inh'/><Cell N='EndArrow' V='0' F='Inh'/><Cell N='LineCap' V='Themed' F='Inh'/><Cell N='BeginArrowSize' V='2' F='Inh'/><Cell N='LineColorTrans' V='Themed' F='Inh'/><Cell N='CompoundType' V='Themed' F='Inh'/><Cell N='FillForegnd' V='Themed' F='Inh'/><Cell N='FillBkgnd' V='Themed' F='Inh'/><Cell N='FillPattern' V='0'/><Cell N='ShdwForegnd' V='Themed' F='Inh'/><Cell N='ShdwPattern' V='Themed' F='Inh'/><Cell N='FillForegndTrans' V='Themed' F='Inh'/><Cell N='FillBkgndTrans' V='Themed' F='Inh'/><Cell N='ShdwForegndTrans' V='Themed' F='Inh'/><Cell N='ShapeShdwType' V='Themed' F='Inh'/><Cell N='ShapeShdwOffsetX' V='Themed' F='Inh'/><Cell N='ShapeShdwOffsetY' V='Themed' F='Inh'/><Cell N='ShapeShdwObliqueAngle' V='Themed' F='Inh'/><Cell N='ShapeShdwScaleFactor' V='Themed' F='Inh'/><Cell N='ShapeShdwBlur' V='Themed' F='Inh'/><Cell N='ShapeShdwShow' V='0' F='Inh'/><Cell N='LineGradientDir' V='Themed' F='Inh'/><Cell N='LineGradientAngle' V='Themed' F='Inh'/><Cell N='FillGradientDir' V='Themed' F='Inh'/><Cell N='FillGradientAngle' V='Themed' F='Inh'/><Cell N='LineGradientEnabled' V='0'/><Cell N='FillGradientEnabled' V='0'/><Cell N='RotateGradientWithShape' V='Themed' F='Inh'/><Cell N='UseGroupGradient' V='Themed' F='Inh'/><Cell N='QuickStyleLineColor' V='100' F='Inh'/><Cell N='QuickStyleFillColor' V='100' F='Inh'/><Cell N='QuickStyleShadowColor' V='100' F='Inh'/><Cell N='QuickStyleFontColor' V='100' F='Inh'/><Cell N='QuickStyleLineMatrix' V='100' F='Inh'/><Cell N='QuickStyleFillMatrix' V='100' F='Inh'/><Cell N='QuickStyleEffectsMatrix' V='0' F='GUARD(0)'/><Cell N='QuickStyleFontMatrix' V='100' F='Inh'/><Cell N='QuickStyleType' V='0' F='Inh'/><Cell N='QuickStyleVariation' V='2'/></StyleSheet><StyleSheet ID='3' NameU='Normal' IsCustomNameU='1' Name='正常' IsCustomName='1' LineStyle='6' FillStyle='6' TextStyle='6'><Cell N='EnableLineProps' V='1'/><Cell N='EnableFillProps' V='1'/><Cell N='EnableTextProps' V='1'/><Cell N='HideForApply' V='0'/><Cell N='LeftMargin' V='0.05555555555555555' U='PT'/><Cell N='RightMargin' V='0.05555555555555555' U='PT'/><Cell N='TopMargin' V='0.05555555555555555' U='PT'/><Cell N='BottomMargin' V='0.05555555555555555' U='PT'/><Cell N='VerticalAlign' V='1' F='Inh'/><Cell N='TextBkgnd' V='0' F='Inh'/><Cell N='DefaultTabStop' V='0.5905511811023622' F='Inh'/><Cell N='TextDirection' V='0' F='Inh'/><Cell N='TextBkgndTrans' V='0' F='Inh'/></StyleSheet><StyleSheet ID='4' NameU='Guide' IsCustomNameU='1' Name='参考线' IsCustomName='1' LineStyle='3' FillStyle='3' TextStyle='3'><Cell N='EnableLineProps' V='1'/><Cell N='EnableFillProps' V='1'/><Cell N='EnableTextProps' V='1'/><Cell N='HideForApply' V='0'/><Cell N='LineWeight' V='0' U='PT'/><Cell N='LineColor' V='#7f7f7f'/><Cell N='LinePattern' V='23'/><Cell N='Rounding' V='Themed' F='Inh'/><Cell N='EndArrowSize' V='2' F='Inh'/><Cell N='BeginArrow' V='0' F='Inh'/><Cell N='EndArrow' V='0' F='Inh'/><Cell N='LineCap' V='Themed' F='Inh'/><Cell N='BeginArrowSize' V='2' F='Inh'/><Cell N='LineColorTrans' V='Themed' F='Inh'/><Cell N='CompoundType' V='Themed' F='Inh'/><Cell N='FillForegnd' V='Themed' F='Inh'/><Cell N='FillBkgnd' V='Themed' F='Inh'/><Cell N='FillPattern' V='0'/><Cell N='ShdwForegnd' V='Themed' F='Inh'/><Cell N='ShdwPattern' V='Themed' F='Inh'/><Cell N='FillForegndTrans' V='Themed' F='Inh'/><Cell N='FillBkgndTrans' V='Themed' F='Inh'/><Cell N='ShdwForegndTrans' V='Themed' F='Inh'/><Cell N='ShapeShdwType' V='Themed' F='Inh'/><Cell N='ShapeShdwOffsetX' V='Themed' F='Inh'/><Cell N='ShapeShdwOffsetY' V='Themed' F='Inh'/><Cell N='ShapeShdwObliqueAngle' V='Themed' F='Inh'/><Cell N='ShapeShdwScaleFactor' V='Themed' F='Inh'/><Cell N='ShapeShdwBlur' V='Themed' F='Inh'/><Cell N='ShapeShdwShow' V='0' F='Inh'/><Cell N='LineGradientDir' V='Themed' F='Inh'/><Cell N='LineGradientAngle' V='Themed' F='Inh'/><Cell N='FillGradientDir' V='Themed' F='Inh'/><Cell N='FillGradientAngle' V='Themed' F='Inh'/><Cell N='LineGradientEnabled' V='0'/><Cell N='FillGradientEnabled' V='0'/><Cell N='RotateGradientWithShape' V='Themed' F='Inh'/><Cell N='UseGroupGradient' V='Themed' F='Inh'/><Cell N='LeftMargin' V='0.05555555555555555' U='PT' F='Inh'/><Cell N='RightMargin' V='0.05555555555555555' U='PT' F='Inh'/><Cell N='TopMargin' V='0'/><Cell N='BottomMargin' V='0'/><Cell N='VerticalAlign' V='2'/><Cell N='TextBkgnd' V='0' F='Inh'/><Cell N='DefaultTabStop' V='0.5905511811023622' F='Inh'/><Cell N='TextDirection' V='0' F='Inh'/><Cell N='TextBkgndTrans' V='0' F='Inh'/><Cell N='NoObjHandles' V='0' F='Inh'/><Cell N='NonPrinting' V='1'/><Cell N='NoCtlHandles' V='0' F='Inh'/><Cell N='NoAlignBox' V='0' F='Inh'/><Cell N='UpdateAlignBox' V='0' F='Inh'/><Cell N='HideText' V='0' F='Inh'/><Cell N='DynFeedback' V='0' F='Inh'/><Cell N='GlueType' V='0' F='Inh'/><Cell N='WalkPreference' V='0' F='Inh'/><Cell N='BegTrigger' V='0' F='No Formula'/><Cell N='EndTrigger' V='0' F='No Formula'/><Cell N='ObjType' V='0' F='Inh'/><Cell N='Comment' V='' F='Inh'/><Cell N='IsDropSource' V='0' F='Inh'/><Cell N='NoLiveDynamics' V='0' F='Inh'/><Cell N='LocalizeMerge' V='0' F='Inh'/><Cell N='NoProofing' V='0' F='Inh'/><Cell N='Calendar' V='0' F='Inh'/><Cell N='LangID' V='zh-CN' F='Inh'/><Cell N='ShapeKeywords' V='' F='Inh'/><Cell N='DropOnPageScale' V='1' F='Inh'/><Cell N='ShapePermeableX' V='1'/><Cell N='ShapePermeableY' V='1'/><Cell N='ShapePermeablePlace' V='1'/><Cell N='Relationships' V='0' F='Inh'/><Cell N='ShapeFixedCode' V='0' F='Inh'/><Cell N='ShapePlowCode' V='0' F='Inh'/><Cell N='ShapeRouteStyle' V='0' F='Inh'/><Cell N='ShapePlaceStyle' V='0' F='Inh'/><Cell N='ConFixedCode' V='0' F='Inh'/><Cell N='ConLineJumpCode' V='0' F='Inh'/><Cell N='ConLineJumpStyle' V='0' F='Inh'/><Cell N='ConLineJumpDirX' V='0' F='Inh'/><Cell N='ConLineJumpDirY' V='0' F='Inh'/><Cell N='ShapePlaceFlip' V='0' F='Inh'/><Cell N='ConLineRouteExt' V='0' F='Inh'/><Cell N='ShapeSplit' V='0' F='Inh'/><Cell N='ShapeSplittable' V='0' F='Inh'/><Cell N='DisplayLevel' V='0' F='Inh'/><Section N='Character'><Row IX='0'><Cell N='Font' V='Themed' F='Inh'/><Cell N='Color' V='4'/><Cell N='Style' V='Themed' F='Inh'/><Cell N='Case' V='0' F='Inh'/><Cell N='Pos' V='0' F='Inh'/><Cell N='FontScale' V='1' F='Inh'/><Cell N='Size' V='0.125'/><Cell N='DblUnderline' V='0' F='Inh'/><Cell N='Overline' V='0' F='Inh'/><Cell N='Strikethru' V='0' F='Inh'/><Cell N='DoubleStrikethrough' V='0' F='Inh'/><Cell N='Letterspace' V='0' F='Inh'/><Cell N='ColorTrans' V='0' F='Inh'/><Cell N='AsianFont' V='Themed' F='Inh'/><Cell N='ComplexScriptFont' V='Themed' F='Inh'/><Cell N='ComplexScriptSize' V='-1' F='Inh'/><Cell N='LangID' V='zh-CN' F='Inh'/></Row></Section></StyleSheet><StyleSheet ID='6' NameU='Theme' IsCustomNameU='1' Name='主题' IsCustomName='1' LineStyle='0' FillStyle='0' TextStyle='0'><Cell N='EnableLineProps' V='1'/><Cell N='EnableFillProps' V='1'/><Cell N='EnableTextProps' V='1'/><Cell N='HideForApply' V='0'/><Cell N='LineWeight' V='Themed' F='THEMEVAL()'/><Cell N='LineColor' V='Themed' F='THEMEVAL()'/><Cell N='LinePattern' V='Themed' F='THEMEVAL()'/><Cell N='Rounding' V='Themed' F='THEMEVAL()'/><Cell N='EndArrowSize' V='2' F='Inh'/><Cell N='BeginArrow' V='0' F='Inh'/><Cell N='EndArrow' V='0' F='Inh'/><Cell N='LineCap' V='Themed' F='THEMEVAL()'/><Cell N='BeginArrowSize' V='2' F='Inh'/><Cell N='LineColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='CompoundType' V='Themed' F='THEMEVAL()'/><Cell N='FillForegnd' V='Themed' F='THEMEVAL()'/><Cell N='FillBkgnd' V='Themed' F='THEMEVAL()'/><Cell N='FillPattern' V='Themed' F='THEMEVAL()'/><Cell N='ShdwForegnd' V='Themed' F='THEMEVAL()'/><Cell N='ShdwPattern' V='Themed' F='THEMEVAL()'/><Cell N='FillForegndTrans' V='Themed' F='THEMEVAL()'/><Cell N='FillBkgndTrans' V='Themed' F='THEMEVAL()'/><Cell N='ShdwForegndTrans' V='Themed' F='THEMEVAL()'/><Cell N='ShapeShdwType' V='Themed' F='THEMEVAL()'/><Cell N='ShapeShdwOffsetX' V='Themed' F='THEMEVAL()'/><Cell N='ShapeShdwOffsetY' V='Themed' F='THEMEVAL()'/><Cell N='ShapeShdwObliqueAngle' V='Themed' F='THEMEVAL()'/><Cell N='ShapeShdwScaleFactor' V='Themed' F='THEMEVAL()'/><Cell N='ShapeShdwBlur' V='Themed' F='THEMEVAL()'/><Cell N='ShapeShdwShow' V='0' F='Inh'/><Cell N='LineGradientDir' V='Themed' F='THEMEVAL()'/><Cell N='LineGradientAngle' V='Themed' F='THEMEVAL()'/><Cell N='FillGradientDir' V='Themed' F='THEMEVAL()'/><Cell N='FillGradientAngle' V='Themed' F='THEMEVAL()'/><Cell N='LineGradientEnabled' V='Themed' F='THEMEVAL()'/><Cell N='FillGradientEnabled' V='Themed' F='THEMEVAL()'/><Cell N='RotateGradientWithShape' V='Themed' F='THEMEVAL()'/><Cell N='UseGroupGradient' V='Themed' F='THEMEVAL()'/><Cell N='BevelTopType' V='Themed' F='THEMEVAL()'/><Cell N='BevelTopWidth' V='Themed' F='THEMEVAL()'/><Cell N='BevelTopHeight' V='Themed' F='THEMEVAL()'/><Cell N='BevelBottomType' V='0' F='Inh'/><Cell N='BevelBottomWidth' V='0' F='Inh'/><Cell N='BevelBottomHeight' V='0' F='Inh'/><Cell N='BevelDepthColor' V='1' F='Inh'/><Cell N='BevelDepthSize' V='0' F='Inh'/><Cell N='BevelContourColor' V='Themed' F='THEMEVAL()'/><Cell N='BevelContourSize' V='Themed' F='THEMEVAL()'/><Cell N='BevelMaterialType' V='Themed' F='THEMEVAL()'/><Cell N='BevelLightingType' V='Themed' F='THEMEVAL()'/><Cell N='BevelLightingAngle' V='Themed' F='THEMEVAL()'/><Cell N='ReflectionTrans' V='Themed' F='THEMEVAL()'/><Cell N='ReflectionSize' V='Themed' F='THEMEVAL()'/><Cell N='ReflectionDist' V='Themed' F='THEMEVAL()'/><Cell N='ReflectionBlur' V='Themed' F='THEMEVAL()'/><Cell N='GlowColor' V='Themed' F='THEMEVAL()'/><Cell N='GlowColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GlowSize' V='Themed' F='THEMEVAL()'/><Cell N='SoftEdgesSize' V='Themed' F='THEMEVAL()'/><Cell N='SketchSeed' V='0' F='Inh'/><Cell N='SketchEnabled' V='Themed' F='THEMEVAL()'/><Cell N='SketchAmount' V='Themed' F='THEMEVAL()'/><Cell N='SketchLineWeight' V='Themed' F='THEMEVAL()'/><Cell N='SketchLineChange' V='Themed' F='THEMEVAL()'/><Cell N='SketchFillChange' V='Themed' F='THEMEVAL()'/><Cell N='QuickStyleLineColor' V='100'/><Cell N='QuickStyleFillColor' V='100'/><Cell N='QuickStyleShadowColor' V='100'/><Cell N='QuickStyleFontColor' V='100'/><Cell N='QuickStyleLineMatrix' V='100'/><Cell N='QuickStyleFillMatrix' V='100'/><Cell N='QuickStyleEffectsMatrix' V='100'/><Cell N='QuickStyleFontMatrix' V='100'/><Cell N='QuickStyleType' V='0' F='Inh'/><Cell N='QuickStyleVariation' V='0' F='Inh'/><Cell N='ColorSchemeIndex' V='65534'/><Cell N='EffectSchemeIndex' V='65534'/><Cell N='ConnectorSchemeIndex' V='65534'/><Cell N='FontSchemeIndex' V='65534'/><Cell N='ThemeIndex' V='65534'/><Cell N='VariationColorIndex' V='65534'/><Cell N='VariationStyleIndex' V='65534'/><Cell N='EmbellishmentIndex' V='65534'/><Section N='Character'><Row IX='0'><Cell N='Font' V='Themed' F='THEMEVAL()'/><Cell N='Color' V='Themed' F='THEMEVAL()'/><Cell N='Style' V='Themed' F='THEMEVAL()'/><Cell N='Case' V='0' F='Inh'/><Cell N='Pos' V='0' F='Inh'/><Cell N='FontScale' V='1' F='Inh'/><Cell N='Size' V='0.1666666666666667' F='Inh'/><Cell N='DblUnderline' V='0' F='Inh'/><Cell N='Overline' V='0' F='Inh'/><Cell N='Strikethru' V='0' F='Inh'/><Cell N='DoubleStrikethrough' V='0' F='Inh'/><Cell N='Letterspace' V='0' F='Inh'/><Cell N='ColorTrans' V='0' F='Inh'/><Cell N='AsianFont' V='Themed' F='THEMEVAL()'/><Cell N='ComplexScriptFont' V='Themed' F='THEMEVAL()'/><Cell N='ComplexScriptSize' V='-1' F='Inh'/><Cell N='LangID' V='zh-CN' F='Inh'/></Row></Section><Section N='FillGradient'><Row IX='0'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='1'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='2'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='3'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='4'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='5'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='6'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='7'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='8'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='9'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row></Section><Section N='LineGradient'><Row IX='0'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='1'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='2'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='3'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='4'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='5'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='6'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='7'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='8'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row><Row IX='9'><Cell N='GradientStopColor' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopColorTrans' V='Themed' F='THEMEVAL()'/><Cell N='GradientStopPosition' V='Themed' F='THEMEVAL()'/></Row></Section></StyleSheet></StyleSheets><DocumentSheet NameU='TheDoc' IsCustomNameU='1' Name='TheDoc' IsCustomName='1' LineStyle='0' FillStyle='0' TextStyle='0'><Cell N='OutputFormat' V='0'/><Cell N='LockPreview' V='0'/><Cell N='AddMarkup' V='0'/><Cell N='ViewMarkup' V='0'/><Cell N='DocLockReplace' V='0' U='BOOL'/><Cell N='NoCoauth' V='0' U='BOOL'/><Cell N='DocLockDuplicatePage' V='0' U='BOOL'/><Cell N='PreviewQuality' V='0'/><Cell N='PreviewScope' V='0'/><Cell N='DocLangID' V='zh-CN'/></DocumentSheet></VisioDocument>";

    const enc = new TextEncoder();

    const esc = (s) =>
        String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
    const num = (n) => {
        const v = Number(n);
        if (!Number.isFinite(v)) return "0";
        return String(Math.round(v * 1e6) / 1e6);
    };
    const inch = (px) => px / PX_PER_IN;
    const color = (c, fallback) => (typeof c === "string" && /^#([0-9a-f]{3}|[0-9a-f]{6})$/i.test(c) ? c : fallback);
    const isNone = (c) => !c || c === "none" || c === "transparent";
    // Visio 内部角度用弧度
    const angleOf = (dx, dy) => (Math.abs(dx) < 1e-9 && Math.abs(dy) < 1e-9 ? 0 : Math.atan2(dy, dx));

    function cell(n, v, f) {
        return f ? `<Cell N="${n}" V="${v}" F="${esc(f)}"/>` : `<Cell N="${n}" V="${v}"/>`;
    }
    function cellU(n, v, u) {
        return `<Cell N="${n}" V="${v}" U="${u}"/>`;
    }

    // ══════════════ 输入归一化 ══════════════
    // 落盘的 .mindflow.json 是扁平坐标（x/y/width/height），而画布上 graph.toJSON()
    // 给的是 X6 原生形态（position / size，连线端点还可能是 {cell, anchor} 引用）。
    // 在这里统一掉，下游只认扁平坐标与绝对端点，技能和产品才走得通同一条代码。
    function anchorPoint(node, ref) {
        const x = Number(node.x) + Number(node.width || 0) / 2;
        const y = Number(node.y) + Number(node.height || 0) / 2;
        const h = Number(node.height || 0);
        const w = Number(node.width || 0);
        const name = anchorNameOf(ref);
        if (name === "top" || name === "n") return { x, y: Number(node.y) };
        if (name === "bottom" || name === "s") return { x, y: Number(node.y) + h };
        if (name === "left" || name === "w") return { x: Number(node.x), y };
        if (name === "right" || name === "e") return { x: Number(node.x) + w, y };
        return { x, y };
    }

    // anchor: {name:"bottom"} / port:"p-bottom" 两种写法都要认
    function anchorNameOf(ref) {
        const a = ref && ref.anchor;
        if (typeof a === "string") return a;
        if (a && typeof a.name === "string") return a.name;
        const p = String((ref && ref.port) || "");
        const m = p.match(/(?:^|[-_])(top|bottom|left|right|n|s|w|e)(?:$|[-_])/i);
        return m ? m[1].toLowerCase() : "";
    }

    function resolveRef(ref, byId) {
        if (!ref) return null;
        if (Number.isFinite(ref.x) && Number.isFinite(ref.y)) return { x: ref.x, y: ref.y };
        const node = byId[ref.cell];
        return node && node.shape !== "edge" ? anchorPoint(node, ref) : null;
    }

    function normalizeCells(doc) {
        const list = (doc && doc.cells) || [];
        const flat = [];
        for (const src of list) {
            const c = Object.assign({}, src);
            if (!Number.isFinite(c.x) && c.position) { c.x = c.position.x; c.y = c.position.y; }
            if (!Number.isFinite(c.width) && c.size) { c.width = c.size.width; c.height = c.size.height; }
            flat.push(c);
        }
        const byId = {};
        flat.forEach((c) => { if (c.id != null) byId[String(c.id)] = c; });
        for (const c of flat) {
            if (c.shape !== "edge") continue;
            const s = resolveRef(c.source, byId);
            const t = resolveRef(c.target, byId);
            if (s) c.source = s;
            if (t) c.target = t;
            if (Array.isArray(c.vertices)) {
                c.vertices = c.vertices
                    .map((v) => resolveRef(v, byId))
                    .filter((v) => v && Number.isFinite(v.x));
            }
        }
        return flat;
    }

    // ══════════════ 几何 ══════════════
    function geometryRect(w, h) {
        return (
            `<Section N="Geometry" IX="0">${cell("NoFill", 0)}${cell("NoLine", 0)}${cell("NoShow", 0)}${cell("NoSnap", 0)}${cell("NoQuickDrag", 0)}` +
            `<Row T="MoveTo" IX="1">${cell("X", 0, "Width*0")}${cell("Y", 0, "Height*0")}</Row>` +
            `<Row T="LineTo" IX="2">${cell("X", num(w), "Width*1")}${cell("Y", 0, "Height*0")}</Row>` +
            `<Row T="LineTo" IX="3">${cell("X", num(w), "Width*1")}${cell("Y", num(h), "Height*1")}</Row>` +
            `<Row T="LineTo" IX="4">${cell("X", 0, "Width*0")}${cell("Y", num(h), "Height*1")}</Row>` +
            `<Row T="LineTo" IX="5">${cell("X", 0, "Width*0")}${cell("Y", 0, "Height*0")}</Row>` +
            `</Section>`
        );
    }

    function geometryPolygon(w, h, pts) {
        const rows = [];
        pts.forEach((p, i) => {
            rows.push(
                `<Row T="${i ? "LineTo" : "MoveTo"}" IX="${i + 1}">${cell("X", num(p.x), `Width*${num(p.x / w)}`)}${cell("Y", num(p.y), `Height*${num(p.y / h)}`)}</Row>`
            );
        });
        rows.push(`<Row T="LineTo" IX="${pts.length + 1}">${cell("X", num(pts[0].x), `Width*${num(pts[0].x / w)}`)}${cell("Y", num(pts[0].y), `Height*${num(pts[0].y / h)}`)}</Row>`);
        return `<Section N="Geometry" IX="0">${cell("NoFill", 0)}${cell("NoLine", 0)}${cell("NoShow", 0)}${cell("NoSnap", 0)}${cell("NoQuickDrag", 0)}${rows.join("")}</Section>`;
    }

    function geometryEllipse() {
        return (
            `<Section N="Geometry" IX="0">${cell("NoFill", 0)}${cell("NoLine", 0)}${cell("NoShow", 0)}${cell("NoSnap", 0)}${cell("NoQuickDrag", 0)}` +
            `<Row T="Ellipse" IX="1">${cell("X", 0.5)}${cell("Y", 0.5)}${cell("A", 0.5)}${cell("B", 0)}${cell("C", 0)}${cell("D", 0.5)}</Row>` +
            `</Section>`
        );
    }

    function geometryLine(len) {
        return (
            `<Section N="Geometry" IX="0">${cell("NoFill", 1)}${cell("NoLine", 0)}${cell("NoShow", 0)}${cell("NoSnap", 0)}${cell("NoQuickDrag", 0)}` +
            `<Row T="MoveTo" IX="1">${cell("X", 0)}${cell("Y", 0)}</Row>` +
            `<Row T="LineTo" IX="2">${cell("X", num(len), "Width*1")}${cell("Y", 0)}</Row>` +
            `</Section>`
        );
    }

    function textSections(label) {
        const fs = Number(label.fontSize) || 12;
        const bold = /bold|[6-9]00/.test(String(label.fontWeight || ""));
        const italic = /italic/.test(String(label.fontStyle || ""));
        const style = (bold ? 1 : 0) + (italic ? 2 : 0);
        const fill = color(label.fill, "#000000");
        const anchor = label.textAnchor === "middle" ? 1 : label.textAnchor === "end" ? 2 : 0;
        const vAlign = label.textVerticalAnchor === "top" ? 0 : label.textVerticalAnchor === "bottom" ? 2 : 1;
        const font = esc(label.fontFamily || "Microsoft YaHei");
        return (
            `<Section N="Character"><Row IX="0">${cell("Font", font)}${cell("AsianFont", font)}${cell("Color", fill)}${cell("Style", style)}${cell("Size", num(inch(fs)))}${cell("LangID", "zh-CN")}</Row></Section>` +
            `<Section N="Paragraph"><Row IX="0">${cell("HorzAlign", anchor)}${cell("SpLine", -1.2)}${cell("SpBefore", 0)}${cell("SpAfter", 0)}</Row></Section>` +
            `<Section N="TextBlock"><Row IX="0">${cell("LeftMargin", 0.03)}${cell("RightMargin", 0.03)}${cell("TopMargin", 0.015)}${cell("BottomMargin", 0.015)}${cell("VerticalAlign", vAlign)}${cell("TextBkgnd", 0)}</Row></Section>`
        );
    }

    // 收集节点/连线的绝对坐标包围盒
    function contentBBox(cells) {
        let x1 = Infinity, y1 = Infinity, x2 = -Infinity, y2 = -Infinity;
        const add = (x, y) => {
            if (x < x1) x1 = x;
            if (y < y1) y1 = y;
            if (x > x2) x2 = x;
            if (y > y2) y2 = y;
        };
        for (const c of cells) {
            if (c.shape === "edge") {
                for (const p of [c.source, ...(c.vertices || []), c.target]) if (p && Number.isFinite(p.x)) add(p.x, p.y);
            } else if (Number.isFinite(c.x) && Number.isFinite(c.y)) {
                add(c.x, c.y);
                add(c.x + (Number(c.width) || 0), c.y + (Number(c.height) || 0));
            }
        }
        if (!Number.isFinite(x1)) return { x: 0, y: 0, w: 800, h: 600 };
        return { x: x1, y: y1, w: Math.max(1, x2 - x1), h: Math.max(1, y2 - y1) };
    }

    function nodePoints(cellData) {
        const pts = cellData && cellData.attrs && cellData.attrs.body ? cellData.attrs.body.points : null;
        if (typeof pts !== "string" || !pts.trim()) return null;
        const arr = pts
            .trim()
            .split(/\s+/)
            .map((pair) => pair.split(",").map(Number))
            .filter((p) => p.length === 2 && Number.isFinite(p[0]) && Number.isFinite(p[1]))
            .map(([x, y]) => ({ x, y }));
        return arr.length >= 3 ? arr : null;
    }

    function nodeShapeXml(c, id, origin, pageHpx) {
        const w = Number(c.width) || 0;
        const h = Number(c.height) || 0;
        if (w <= 0 || h <= 0) return "";
        const body = (c.attrs && c.attrs.body) || {};
        const label = (c.attrs && c.attrs.label) || {};
        const text = typeof label.text === "string" ? label.text : (c.data && c.data.text) || "";
        const hasText = text.trim().length > 0;
        const fill = body.fill ?? c.fill;
        const stroke = body.stroke ?? c.stroke;
        const sw = Number(body.strokeWidth ?? c.strokeWidth ?? 1) || 0;
        const rx = Number(body.rx ?? 0) || 0;
        const dashed = /dash|dot/.test(String(body.strokeDasharray || ""));

        const x = inch(c.x - origin.x + origin.pad);
        const y = inch(pageHpx - (c.y - origin.y + origin.pad) - h);
        const W = inch(w);
        const H = inch(h);

        const kind = (c.data && c.data.shape) || "";
        const pts = nodePoints(c);
        // 几何坐标同样走 Visio 内部单位（英寸），否则形状会被放大 96 倍
        let geom;
        if (kind === "circle") geom = geometryEllipse();
        else if (pts) geom = geometryPolygon(W, H, pts.map((p) => ({ x: inch(p.x), y: inch(p.y) })));
        else geom = geometryRect(W, H);

        const cells = [
            cell("PinX", num(x + W / 2)),
            cell("PinY", num(y + H / 2)),
            cell("Width", num(W)),
            cell("Height", num(H)),
            cell("LocPinX", num(W / 2), "Width*0.5"),
            cell("LocPinY", num(H / 2), "Height*0.5"),
            cell("Angle", 0),
            cell("FlipX", 0),
            cell("FlipY", 0),
            cell("ResizeMode", 0),
            cell("FillPattern", isNone(fill) ? 0 : 1),
            isNone(fill) ? "" : cell("FillForegnd", color(fill, "#FFFFFF")),
            isNone(fill) ? "" : cell("FillBkgnd", color(fill, "#FFFFFF")),
            cell("LinePattern", isNone(stroke) || sw <= 0 ? 0 : dashed ? 2 : 1),
            isNone(stroke) ? "" : cell("LineColor", color(stroke, "#000000")),
            cell("LineWeight", num(inch(Math.max(0.8, sw)))),
            cell("Rounding", num(inch(kind === "terminator" ? h / 2 : rx))),
            cell("LineColorTrans", 0),
            cell("FillForegndTrans", 0),
            cell("ShapeShdwShow", 0),
        ].filter(Boolean);

        const textXml = hasText ? `<Text>${esc(text)}</Text>` : "";
        return (
            `<Shape ID="${id}" Type="Shape" LineStyle="3" FillStyle="3" TextStyle="3">${cells.join("")}` +
            `${geom}${hasText ? textSections(label) : ""}${textXml}</Shape>`
        );
    }

    function edgeShapeXml(c, id, origin, pageHpx) {
        const pts = [c.source, ...(c.vertices || []), c.target].filter((p) => p && Number.isFinite(p.x));
        if (pts.length < 2) return "";
        // 去重 + 去掉共线中间点
        const clean = [];
        for (const p of pts) {
            const last = clean[clean.length - 1];
            if (!last || Math.abs(last.x - p.x) > 0.01 || Math.abs(last.y - p.y) > 0.01) clean.push(p);
        }
        const segs = [];
        for (let i = 1; i < clean.length; i++) {
            const a = clean[i - 1], b = clean[i];
            const prev = clean[i - 2];
            if (prev && segs.length) {
                const sameX = Math.abs(prev.x - a.x) < 0.01 && Math.abs(a.x - b.x) < 0.01;
                const sameY = Math.abs(prev.y - a.y) < 0.01 && Math.abs(a.y - b.y) < 0.01;
                if (sameX || sameY) {
                    segs[segs.length - 1] = [segs[segs.length - 1][0], b];
                    continue;
                }
            }
            segs.push([a, b]);
        }
        if (!segs.length) return "";

        const line = (c.attrs && c.attrs.line) || {};
        const stroke = line.stroke ?? c.stroke;
        const sw = Number(line.strokeWidth ?? c.strokeWidth ?? 1) || 1;
        const dashed = /dash|dot/.test(String(line.strokeDasharray || ""));
        const arrow = !!line.targetMarker;
        const colorHex = color(stroke, "#000000");

        const shapes = [];
        segs.forEach(([a, b], i) => {
            const ax = a.x - origin.x + origin.pad, ay = pageHpx - (a.y - origin.y + origin.pad);
            const bx = b.x - origin.x + origin.pad, by = pageHpx - (b.y - origin.y + origin.pad);
            const dx = bx - ax, dy = by - ay;
            const len = Math.hypot(dx, dy);
            if (len < 0.01) return;
            const sid = id * 100 + i + 1;
            const cells = [
                cell("PinX", num(inch((ax + bx) / 2)), "(BeginX+EndX)/2"),
                cell("PinY", num(inch((ay + by) / 2)), "(BeginY+EndY)/2"),
                cell("Width", num(inch(len)), "SQRT((EndX-BeginX)^2+(EndY-BeginY)^2)"),
                cell("Height", 0),
                cell("LocPinX", num(inch(len) / 2), "Width*0.5"),
                cell("LocPinY", 0, "Height*0.5"),
                cell("Angle", num(angleOf(dx, dy)), "ATAN2(EndY-BeginY,EndX-BeginX)"),
                cell("FlipX", 0),
                cell("FlipY", 0),
                cell("ResizeMode", 0),
                cell("BeginX", num(inch(ax))),
                cell("BeginY", num(inch(ay))),
                cell("EndX", num(inch(bx))),
                cell("EndY", num(inch(by))),
                cell("LinePattern", isNone(stroke) ? 0 : dashed ? 2 : 1),
                isNone(stroke) ? "" : cell("LineColor", colorHex),
                cell("LineWeight", num(inch(sw))),
                cell("LineCap", 0),
                cell("BeginArrow", 0),
                cell("EndArrow", arrow && i === segs.length - 1 ? 4 : 0),
                cell("EndArrowSize", 2),
                cell("BeginArrowSize", 2),
            ];
            shapes.push(`<Shape ID="${sid}" Type="Shape" LineStyle="3" FillStyle="3" TextStyle="3">${cells.join("")}${geometryLine(inch(len))}</Shape>`);
        });
        return shapes.join("");
    }

    function buildPageXml(cells) {
        const bb = contentBBox(cells);
        const pad = 24;
        const pageHpx = bb.h + pad * 2;
        const pageW = (bb.w + pad * 2) / PX_PER_IN;
        const pageH = pageHpx / PX_PER_IN;
        const origin = { x: bb.x, y: bb.y, pad };

        const ordered = cells
            .map((c, i) => ({ c, i }))
            .sort((a, b) => (Number(a.c.zIndex ?? 0) - Number(b.c.zIndex ?? 0)) || a.i - b.i)
            .map((v) => v.c);

        let id = 0;
        const shapes = [];
        for (const c of ordered) {
            const xml = c.shape === "edge"
                ? edgeShapeXml(c, ++id, origin, pageHpx)
                : nodeShapeXml(c, ++id, origin, pageHpx);
            if (xml) shapes.push(xml);
        }

        const page =
            `<?xml version="1.0" encoding="utf-8"?>` +
            `<PageContents xmlns="${NS_MAIN}" xmlns:r="${NS_REL}" xml:space="preserve"><Shapes>${shapes.join("")}</Shapes></PageContents>`;
        return { page, pageW, pageH, shapeCount: shapes.reduce((n, s) => n + (s.match(/<Shape /g) || []).length, 0) };
    }

    // ══════════════ 包内各部件 ══════════════
    function buildPackageParts(doc, opts) {
        const templateXml = opts.templateXml || globalThis.MF_VSDX_TEMPLATE || TEMPLATE_XML;
        const title = opts.title || (doc && doc.mfDoc && doc.mfDoc.title) || "diagram";
        const cells = normalizeCells(doc).filter((c) => c.visible !== false && (c.shape === "edge" ? c.source && c.target : c.x != null));
        const { page, pageW, pageH, shapeCount } = buildPageXml(cells);
        const now = new Date().toISOString().replace(/\.\d+Z$/, "Z");

        const pagesXml =
            `<?xml version="1.0" encoding="utf-8"?>` +
            `<Pages xmlns="${NS_MAIN}" xmlns:r="${NS_REL}" xml:space="preserve">` +
            `<Page ID="0" NameU="Page-1" Name="页-1" ViewScale="-1" ViewCenterX="${num(pageW / 2)}" ViewCenterY="${num(pageH / 2)}">` +
            `<PageSheet LineStyle="0" FillStyle="0" TextStyle="0">` +
            cell("PageWidth", num(pageW)) +
            cell("PageHeight", num(pageH)) +
            cell("ShdwOffsetX", 0.1181102362204724) +
            cell("ShdwOffsetY", -0.1181102362204724) +
            cellU("PageScale", 0.03937007874015748, "MM") +
            cellU("DrawingScale", 0.03937007874015748, "MM") +
            cell("DrawingSizeType", 0) +
            cell("DrawingScaleType", 0) +
            cell("InhibitSnap", 0) +
            cell("UIVisibility", 0) +
            cell("ShdwType", 0) +
            cell("ShdwScaleFactor", 1) +
            cell("DrawingResizeType", 1) +
            `</PageSheet><Rel r:id="rId1"/></Page></Pages>`;

        const windowsXml =
            `<?xml version="1.0" encoding="utf-8"?>` +
            `<Windows ClientWidth="1600" ClientHeight="900" xmlns="${NS_MAIN}" xmlns:r="${NS_REL}" xml:space="preserve">` +
            `<Window ID="0" WindowType="Drawing" WindowState="1073741824" WindowLeft="0" WindowTop="0" WindowWidth="1600" WindowHeight="900" ContainerType="Page" Page="0" ViewScale="-1" ViewCenterX="${num(pageW / 2)}" ViewCenterY="${num(pageH / 2)}">` +
            `<ShowRulers>1</ShowRulers><ShowGrid>1</ShowGrid><ShowPageBreaks>0</ShowPageBreaks><ShowGuides>1</ShowGuides><ShowConnectionPoints>1</ShowConnectionPoints>` +
            `<GlueSettings>9</GlueSettings><SnapSettings>65847</SnapSettings><SnapExtensions>34</SnapExtensions><SnapAngles/><DynamicGridEnabled>1</DynamicGridEnabled><TabSplitterPos>0.5</TabSplitterPos>` +
            `</Window></Windows>`;

        const contentTypes =
            `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>` +
            `<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">` +
            `<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>` +
            `<Default Extension="xml" ContentType="application/xml"/>` +
            `<Override PartName="/visio/document.xml" ContentType="application/vnd.ms-visio.drawing.main+xml"/>` +
            `<Override PartName="/visio/pages/pages.xml" ContentType="application/vnd.ms-visio.pages+xml"/>` +
            `<Override PartName="/visio/pages/page1.xml" ContentType="application/vnd.ms-visio.page+xml"/>` +
            `<Override PartName="/visio/windows.xml" ContentType="application/vnd.ms-visio.windows+xml"/>` +
            `<Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/>` +
            `<Override PartName="/docProps/app.xml" ContentType="application/vnd.openxmlformats-officedocument.extended-properties+xml"/>` +
            `</Types>`;

        const rootRels =
            `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>` +
            `<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">` +
            `<Relationship Id="rId1" Type="http://schemas.microsoft.com/visio/2010/relationships/document" Target="visio/document.xml"/>` +
            `<Relationship Id="rId2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/>` +
            `<Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties" Target="docProps/app.xml"/>` +
            `</Relationships>`;

        const docRels =
            `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>` +
            `<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">` +
            `<Relationship Id="rId1" Type="http://schemas.microsoft.com/visio/2010/relationships/pages" Target="pages/pages.xml"/>` +
            `<Relationship Id="rId2" Type="http://schemas.microsoft.com/visio/2010/relationships/windows" Target="windows.xml"/>` +
            `</Relationships>`;

        const pagesRels =
            `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>` +
            `<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">` +
            `<Relationship Id="rId1" Type="http://schemas.microsoft.com/visio/2010/relationships/page" Target="page1.xml"/>` +
            `</Relationships>`;

        const coreXml =
            `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>` +
            `<cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">` +
            `<dc:title>${esc(title)}</dc:title><dc:creator>MindFlow</dc:creator><cp:lastModifiedBy>MindFlow</cp:lastModifiedBy>` +
            `<dcterms:created xsi:type="dcterms:W3CDTF">${now}</dcterms:created><dcterms:modified xsi:type="dcterms:W3CDTF">${now}</dcterms:modified>` +
            `<dc:language>zh-CN</dc:language></cp:coreProperties>`;

        const appXml =
            `<?xml version="1.0" encoding="UTF-8" standalone="yes"?>` +
            `<Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties" xmlns:vt="http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes">` +
            `<Template></Template><Application>Microsoft Visio</Application><ScaleCrop>false</ScaleCrop>` +
            `<HeadingPairs><vt:vector size="2" baseType="variant"><vt:variant><vt:lpstr>页</vt:lpstr></vt:variant><vt:variant><vt:i4>1</vt:i4></vt:variant></vt:vector></HeadingPairs>` +
            `<TitlesOfParts><vt:vector size="1" baseType="lpstr"><vt:lpstr>页-1</vt:lpstr></vt:vector></TitlesOfParts>` +
            `<Company></Company><LinksUpToDate>false</LinksUpToDate><SharedDoc>false</SharedDoc><HyperlinksChanged>false</HyperlinksChanged><AppVersion>16.0000</AppVersion></Properties>`;

        return {
            files: [
                { name: "[Content_Types].xml", data: contentTypes },
                { name: "_rels/.rels", data: rootRels },
                { name: "docProps/core.xml", data: coreXml },
                { name: "docProps/app.xml", data: appXml },
                { name: "visio/document.xml", data: templateXml },
                { name: "visio/_rels/document.xml.rels", data: docRels },
                { name: "visio/pages/pages.xml", data: pagesXml },
                { name: "visio/pages/_rels/pages.xml.rels", data: pagesRels },
                { name: "visio/pages/page1.xml", data: page },
                { name: "visio/windows.xml", data: windowsXml },
            ],
            stats: { shapeCount, pageW, pageH },
        };
    }

    // ══════════════ ZIP（OPC 容器） ══════════════
    const CRC_TABLE = (() => {
        const table = new Uint32Array(256);
        for (let n = 0; n < 256; n++) {
            let c = n;
            for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
            table[n] = c >>> 0;
        }
        return table;
    })();

    function crc32(buf) {
        let c = 0xffffffff;
        for (let i = 0; i < buf.length; i++) c = CRC_TABLE[(c ^ buf[i]) & 0xff] ^ (c >>> 8);
        return (c ^ 0xffffffff) >>> 0;
    }

    function toBytes(data) {
        if (typeof data === "string") return enc.encode(data);
        // ArrayBuffer.isView 跨 realm 也认（instanceof 在 vm / worker 里会漏判）
        if (ArrayBuffer.isView(data)) return new Uint8Array(data.buffer, data.byteOffset, data.byteLength);
        if (data instanceof ArrayBuffer) return new Uint8Array(data);
        return enc.encode(String(data));
    }

    function concatBytes(chunks) {
        let size = 0;
        for (const ch of chunks) size += ch.length;
        const out = new Uint8Array(size);
        let at = 0;
        for (const ch of chunks) {
            for (let i = 0; i < ch.length; i++) out[at + i] = ch[i];
            at += ch.length;
        }
        return out;
    }

    // 直接按下标写小端：不碰 DataView，浏览器与 Node 的 realm 差异就影响不到打包
    function put16(b, at, v) {
        b[at] = v & 255;
        b[at + 1] = (v >>> 8) & 255;
    }
    function put32(b, at, v) {
        b[at] = v & 255;
        b[at + 1] = (v >>> 8) & 255;
        b[at + 2] = (v >>> 16) & 255;
        b[at + 3] = (v >>> 24) & 255;
    }

    // entries: [{name, raw, body, method}] —— 压缩策略由调用方决定，容器写法只有一份
    function assembleZip(entries) {
        const now = new Date();
        const dosTime = ((now.getHours() << 11) | (now.getMinutes() << 5) | (now.getSeconds() >> 1)) & 0xffff;
        const dosDate = (((now.getFullYear() - 1980) << 9) | ((now.getMonth() + 1) << 5) | now.getDate()) & 0xffff;
        const locals = [];
        const centrals = [];
        let offset = 0;

        for (const f of entries) {
            const crc = crc32(f.raw);

            const local = new Uint8Array(30);
            put32(local, 0, 0x04034b50);
            put16(local, 4, 20);
            put16(local, 6, 0x0800);
            put16(local, 8, f.method);
            put16(local, 10, dosTime);
            put16(local, 12, dosDate);
            put32(local, 14, crc);
            put32(local, 18, f.body.length);
            put32(local, 22, f.raw.length);
            put16(local, 26, f.name.length);
            put16(local, 28, 0);
            locals.push(local, f.name, f.body);

            const central = new Uint8Array(46);
            put32(central, 0, 0x02014b50);
            put16(central, 4, 20);
            put16(central, 6, 20);
            put16(central, 8, 0x0800);
            put16(central, 10, f.method);
            put16(central, 12, dosTime);
            put16(central, 14, dosDate);
            put32(central, 16, crc);
            put32(central, 20, f.body.length);
            put32(central, 24, f.raw.length);
            put16(central, 28, f.name.length);
            put16(central, 30, 0);
            put16(central, 32, 0);
            put16(central, 34, 0);
            put16(central, 36, 0);
            put32(central, 38, 0);
            put32(central, 42, offset);
            centrals.push(central, f.name);

            offset += 30 + f.name.length + f.body.length;
        }

        const centralBuf = concatBytes(centrals);
        const eocd = new Uint8Array(22);
        put32(eocd, 0, 0x06054b50);
        put16(eocd, 4, 0);
        put16(eocd, 6, 0);
        put16(eocd, 8, entries.length);
        put16(eocd, 10, entries.length);
        put32(eocd, 12, centralBuf.length);
        put32(eocd, 16, offset);
        put16(eocd, 20, 0);

        return concatBytes([...locals, centralBuf, eocd]);
    }

    function makeEntries(files, deflate) {
        return files.map((f) => {
            const name = enc.encode(f.name);
            const raw = toBytes(f.data);
            const packed = deflate ? deflate(raw) : null;
            const useDeflate = packed && packed.length > 0 && packed.length < raw.length;
            return {
                name,
                raw,
                method: useDeflate ? 8 : 0,
                body: useDeflate ? packed : raw,
            };
        });
    }

    /** 同步打包：opts.deflate 缺省时整包走 STORE（未压缩，仍是合法 ZIP） */
    function zip(files, opts) {
        return assembleZip(makeEntries(files, opts && opts.deflate));
    }

    /** 异步打包：浏览器里用 CompressionStream 出 raw deflate，与 Node 产物同构 */
    async function zipAsync(files) {
        const entries = [];
        for (const f of files) {
            const name = enc.encode(f.name);
            const raw = toBytes(f.data);
            const packed = await deflateRaw(raw);
            const useDeflate = packed && packed.length > 0 && packed.length < raw.length;
            entries.push({ name, raw, method: useDeflate ? 8 : 0, body: useDeflate ? packed : raw });
        }
        return assembleZip(entries);
    }

    async function deflateRaw(bytes) {
        if (typeof CompressionStream !== "function" || typeof Blob !== "function") return null;
        try {
            const stream = new Blob([bytes]).stream().pipeThrough(new CompressionStream("deflate-raw"));
            return new Uint8Array(await new Response(stream).arrayBuffer());
        } catch (err) { return null; }
    }

    // ══════════════ 对外入口 ══════════════
    function build(doc, opts) {
        const o = opts || {};
        const { files, stats } = buildPackageParts(doc, o);
        return { bytes: zip(files, o), stats };
    }

    async function buildAsync(doc, opts) {
        const o = opts || {};
        const { files, stats } = buildPackageParts(doc, o);
        return { bytes: await zipAsync(files), stats };
    }

    window.MF_VSDX = {
        TEMPLATE_FILE: "visio/document.xml",
        TEMPLATE_XML,
        normalizeCells,
        buildParts: (doc, opts) => buildPackageParts(doc, opts || {}),
        zip,
        zipAsync,
        build,
        buildAsync,
    };

    // ══════════════ 产品接线 ══════════════
    // 1.core.js 的 MF_EXPORT("vsdx") 找的是这个钩子（与 MF_BUILD_MARKDOWN 同一套路）：
    // 交出一段 .vsdx 字节，落盘仍由宿主弹「另存为」。技能侧不会走到这里。
    if (typeof window !== "undefined" && window.MF_SERIALIZE) {
        window.MF_BUILD_VSDX = async function () {
            const data = window.MF_SERIALIZE();
            if (!data || !data.cells || !data.cells.length) throw new Error("画布是空的");
            const r = await buildAsync(data, { title: (data.mfDoc && data.mfDoc.title) || "思维导图" });
            if (!r.stats.shapeCount) throw new Error("画面上没有可导出的图形");
            return r;
        };
    }
})();
