# 画布接缝表面积报告

> 由 `tools/report-seam-surface.js` 生成。用途：把「114 个细粒度命令」拆成可合并的组。

## 总览

| 指标 | 数值 |
|---|---|
| 宿主调用的不同画布函数 | 108 |
| 宿主调用点合计 | 130 |
| 画布已定义 window.* 函数 | 559 |
| 上行消息类型（postToHost） | 36 |
| 调用了但画布未定义（疑似死调用/拼错） | 0 |
| 画布定义但宿主不调用（多为画布内部 API，非缺陷） | 451 |

## 收敛进度（第二期，2026-11-13）

已落地的两个**领域入口**（新代码优先走它们，不要再为「多个字段一起改」新增 window.*）：

| 入口 | 取代什么 | 效果 |
|---|---|---|
| `applyCellPatch(cellId, patch)` | 10 条 `updateCell*` / `setCellRotation` / `applySymbolVariant` / `updateSingleTerminalProps` | 属性对话框「应用」10 次往返 → **1 次** |
| `canvasBatch([{fn,args}…])` | 任意 N 条无返回值命令 | N 次往返 → **1 次**（逐条 try/catch） |

已批量化到位的调用点：`ApplyDevicePropertiesFromDialogAsync`（10 → 1，断言在 `verify-seam-contract.js` E 组）。
仍待收敛的组见下方「合并候选」；**查询类不能进批量通道**（需要拿返回值），只能做批量快照。

## 合并候选（按领域分组）

### 命令面收敛入口（第二期） —— 2 个函数 / 2 个调用点

```
applyCellPatch  (1)
canvasBatch  (1)
```

### 单元格显示属性 —— 5 个函数 / 5 个调用点

```
updateCellAttributes  (1)
updateCellLabel  (1)
updateCellPortLabel  (1)
updateCellPortLabelOffset  (1)
updateCellPortPosition  (1)
```

### 导出（图/清单/规格） —— 8 个函数 / 10 个调用点

```
exportCadEntities  (2)
exportComponentSpecs  (1)
exportDiagram  (1)
exportDiagramSync  (1)
exportDiagramToPng  (1)
exportDiagramToSvg  (1)
exportSemanticDiagram  (1)
exportWireList  (2)
```

### AI 落图 —— 6 个函数 / 15 个调用点

```
applyAiGeneratedDiagram  (4)
applyPlcSignals  (2)
applySymbolManifest  (1)
applySymbolVariant  (1)
loadDiagram  (3)
setSheetKind  (4)
```

### 选中/编辑动作 —— 9 个函数 / 12 个调用点

```
canvasRedo  (2)
canvasUndo  (2)
changeZOrder  (1)
clearEdgeVertices  (1)
clearLiveStates  (1)
deleteSelectedCells  (2)
toggleCanvasGrid  (1)
togglePortsVisibility  (1)
toggleWireLabelDraggable  (1)
```

### 视图与画布状态 —— 9 个函数 / 11 个调用点

```
setCanvasTheme  (1)
setGraphZoom  (1)
setGridSize  (2)
setGridType  (1)
setWireRoutingMode  (2)
stepGraphZoom  (1)
syncZoomToHost  (1)
toggleCanvasGrid  (1)
zoomToFitGraph  (1)
```

### 端子/PLC 配置 —— 12 个函数 / 14 个调用点

```
applyPlcAssignmentList  (1)
applyPlcSignals  (2)
applyTerminalStripConfig  (1)
getSelectedTerminalIds  (1)
scanAllPlcChannelsOnGraph  (2)
scanAllTerminalsOnGraph  (1)
setTerminalDirection  (1)
setTerminalPotential  (1)
startTerminalCrossingLine  (1)
updateAllPlcPortsConfig  (1)
updateSinglePlcPortConfig  (1)
updateSingleTerminalProps  (1)
```

### 查询（应改为批量快照） —— 5 个函数 / 6 个调用点

```
getCellDisplayInfo  (1)
getDanglingPortsReport  (1)
getSelectedTerminalIds  (1)
scanAllPlcChannelsOnGraph  (2)
scanAllTerminalsOnGraph  (1)
```

## 未归组（需逐个确认归属）

```
__applyGatedPots  (1)   ViewModels\ElectricalDesignViewModel.cs
__applySupplyGroups  (1)   ViewModels\ElectricalDesignViewModel.cs
__collectRuntimeState  (1)   ViewModels\ElectricalDesignViewModel.cs
__electricalRuleCheckPage  (1)   ViewModels\ElectricalDesignViewModel.cs
__getSwitchStates  (1)   ViewModels\ElectricalDesignViewModel.cs
__renameStructureCode  (1)   ViewModels\ElectricalDesignViewModel.cs
addGlandPortToCell  (1)   ViewModels\ElectricalDesignViewModel.cs
alignComponents  (1)   ViewModels\ElectricalDesignViewModel.cs
applyCrossRefIndex  (1)   ViewModels\ElectricalDesignViewModel.cs
applySystemSymbolProps  (1)   ViewModels\ElectricalDesignViewModel.cs
assignPotentialSequence  (1)   ViewModels\ElectricalDesignViewModel.cs
autoPlaceConnectionDefinitionPoints  (1)   ViewModels\ElectricalDesignViewModel.cs
computeProjectCrossRefs  (1)   ViewModels\ElectricalDesignViewModel.cs
createProjectCoverSheet  (1)   ViewModels\ElectricalDesignViewModel.cs
createProjectDirectorySheet  (1)   ViewModels\ElectricalDesignViewModel.cs
deleteCellById  (1)   ViewModels\ElectricalDesignViewModel.cs
flipComponentHorizontal  (1)   ViewModels\ElectricalDesignViewModel.cs
flipComponentVertical  (1)   ViewModels\ElectricalDesignViewModel.cs
focusCellByIdOrLabel  (1)   ViewModels\ElectricalDesignViewModel.cs
focusCellByLabel  (1)   ViewModels\ElectricalDesignViewModel.cs
generate2DPanelLayoutFromSchematic  (2)   ViewModels\ElectricalDesignViewModel.cs
highlightIssues  (1)   ViewModels\ElectricalDesignViewModel.cs
insertStandardA3Border  (1)   ViewModels\ElectricalDesignViewModel.cs
insertTableForm  (1)   ViewModels\ElectricalDesignViewModel.cs
insertWireVertexAtMidpoint  (1)   ViewModels\ElectricalDesignViewModel.cs
loadSymbolLibrary  (1)   ViewModels\ElectricalDesignViewModel.cs
notifyNodeSelected  (1)   ViewModels\ElectricalDesignViewModel.cs
placeCableMarker  (1)   ViewModels\ElectricalDesignViewModel.cs
placeInterruptionPointArray  (1)   ViewModels\ElectricalDesignViewModel.cs
placeInterruptionPointArrayAtViewCenter  (1)   ViewModels\ElectricalDesignViewModel.cs
removeGlandPortFromCell  (1)   ViewModels\ElectricalDesignViewModel.cs
renumberAllWires  (2)   ViewModels\ElectricalDesignViewModel.cs
rotateSelectedComponent  (1)   ViewModels\ElectricalDesignViewModel.cs
scaleComponentSize  (1)   ViewModels\ElectricalDesignViewModel.cs
setCablePresets  (1)   ViewModels\ElectricalDesignViewModel.cs
setComponentLineStyle  (1)   ViewModels\ElectricalDesignViewModel.cs
setComponentPosition  (1)   ViewModels\ElectricalDesignViewModel.cs
setComponentSize  (1)   ViewModels\ElectricalDesignViewModel.cs
setCustomCanvasBackground  (1)   ViewModels\ElectricalDesignViewModel.cs
setEdgeCableSpec  (1)   ViewModels\ElectricalDesignViewModel.cs
setGlandPlacementMode  (1)   ViewModels\ElectricalDesignViewModel.cs
setPendingComponent  (1)   ViewModels\ElectricalDesignViewModel.cs
setPortLineColorToSelection  (1)   ViewModels\ElectricalDesignViewModel.cs
setRunMode  (1)   ViewModels\ElectricalDesignViewModel.cs
setTableMacroContext  (1)   ViewModels\ElectricalDesignViewModel.cs
setWireNumberRule  (2)   ViewModels\ElectricalDesignViewModel.cs
startCableDefinitionLine  (1)   ViewModels\ElectricalDesignViewModel.cs
startDrawDimension  (1)   ViewModels\ElectricalDesignViewModel.cs
startDrawPrimitive  (2)   ViewModels\ElectricalDesignViewModel.cs
syncCatalogSymbols  (1)   ViewModels\ElectricalDesignViewModel.cs
updateAllContactImages  (1)   ViewModels\ElectricalDesignViewModel.cs
updateEdgeWireNumber  (1)   ViewModels\ElectricalDesignViewModel.cs
updateEdgeWireNumberLayout  (1)   ViewModels\ElectricalDesignViewModel.cs
updateElementTextLayout  (2)   ViewModels\ElectricalDesignViewModel.cs
updateSheetTitleBlock  (1)   ViewModels\ElectricalDesignViewModel.cs
updateTableForms  (1)   ViewModels\ElectricalDesignViewModel.cs
updateTextScaleForType  (1)   ViewModels\ElectricalDesignViewModel.cs
```

## 调用了但画布未定义

（无）

## 画布定义但宿主不调用（信息项：多数由画布内部或其它 JS 调用，不必处理）

```
BACKGROUND_BODY_SELECTABLE_TYPES, BACKGROUND_SELECTABLE_TYPES, BACKGROUND_SYMBOL_TYPES, CABLE_CORE_COLORS, CABLE_CORE_COLOR_HEX, CABLE_DEF_LINE_GEOM, CABLE_INFER_FALLBACK, CABLE_INFER_NAME_RULES, CABLE_INFER_POWER, CABLE_INFER_RULES, CABLE_MARKER_SPECS, CABLE_PRESET_FALLBACK, CABLE_ROT_LABEL, CABLE_ROT_STATES, CAD_EXPORT_LAYERS, CAD_LAYERS, CANVAS_THEMES, CANVAS_THEME_COLOR_MAP, CANVAS_THEME_STATE, CORNER_DIRECTIONS, CROSSING_LINE_MODE, CURRENT_DRAW_TOOL, CURRENT_SHEET_KIND, CURRENT_TERMINAL_LINE_MODE, DEFAULT_GRID_SIZE, DOT_GRID_BG, DRAW_LINE_CHAIN_END, DRAW_SESSION, ELECTRICAL_RULE_CATALOG, ELECTRICAL_TABLE_FORMS, EPLAN_ANNOTATION_TYPES, EPLAN_JS_BUILD, EPLAN_MANHATTAN_EXCLUDE_NODES, EPLAN_XREF, EPLAN_XREF_DEVICE_TYPES, EPLAN_XREF_SELECTORS, EPLAN_XREF_TOKENS, GLAND_GROUP, GLAND_SIDES, GLAND_SIDE_LABEL, INTERRUPTION_DIRECTIONS, INTERRUPTION_LEGACY_MAP, INTERRUPTION_ROTATE_ORDER, MODULE_LABEL_FONT, MODULE_LABEL_GAP, MODULE_LABEL_GAP_SIDE, MODULE_LABEL_MARGIN, MODULE_PORT_LABEL, PANEL_DEVICE_MAP, PORT_CIRCLE_R, PORT_LABEL_ARGS, PORT_LABEL_FONT, PORT_LABEL_GAP, PORT_LABEL_GAP_H, PORT_LINE_COLORS, POTENTIAL_COLORS, POTENTIAL_DC_COLORS, POTENTIAL_OPTIONS, POTENTIAL_PASSTHROUGH_TYPES, POTENTIAL_PORT_CHANNELS, POTENTIAL_PRIORITY, SCALE_MODEL_VERSION, SHEET_KIND_LABEL, SNAP_SCREEN_PX, SYMBOL_DEFS, SYMBOL_KIND_LABEL, SYMBOL_LIBRARY_STATE, SYMBOL_VARIANTS_MAP, SYS_CABINET_TYPES, SYS_GLAND_R, SYS_GLAND_STROKE, TABLE_FORM_DATA, TABLE_MACRO_LABEL, TERMINAL_DIRECTIONS, TNODE_DIRECTIONS, WIRE_CORNER_RADIUS, WIRE_DEFAULT_STROKE, WIRE_GEOMETRY_TYPES, WIRE_IRON_ALIGN_TOL, WIRE_IRON_RULES, WIRE_NUMBER_RULE, WIRE_ROUTING, ZORDER_LABELS, __CABLE_PRESETS, __COMMON_SYMBOL_TYPES, __EPLAN_OBSTACLE_ROUTER_INSTALLED, __FRAME_SYMBOL_TYPES, __INLINE_SYMBOL_TYPES, __TABLE_FORM_SYMBOL_TYPES, __applyRuntimeState, __autoNumberDistributedIo, __beginDirtySuppress, __btnEcho, __btnKindOf, __btnPressed, __btnReleaseTimers, __cancelPlacementsOfThisGesture, __centerTextNote, __channelBitOf, __channelIndex, __channelOfCell, __clearPreviewEdges, __coilEnergized, __coilLive, __collectSignalPath, __computeWireRoutePoints, __contactForChannel, __crossReferenceTokenAt, __definedPots, __deviceTag, __diagReturnPath, __dirtySuppressTimer, __enforceBlockedPaths, __ensureHitBox, __eplanInstallSafeRoundedConnector, __eplanNodeById, __eplanPortPos, __eplanRoutingExcludeNodes, __eplanSafeRouter, __findTitleBlockFrameNode, __frTrippedAny, __frTrippedOf, __ghostAutoConnect, __ghostSpawning, __glandPlacedAt, __hasPlcIo, __hostGatedPots, __inputMirror, __installCrossRefClickToJump, __isCommonSymbolType, __isConducting, __isConductorNode, __isCoverSheetSymbolType, __isCrossableWire, __isDirectorySheetSymbolType, __isFrameSymbolType, __isRoutingTransparentNode, __isSwitchType, __isSymbolAllowedOnSheet, __isTableFormSymbolType, __isTitleFrameSymbolType, __lastCrossRefJump, __lastPlcSignals, __learnSupplyGroups, __liveAllowed, __loadPathOk, __lookupChannel, __manhattanFallbackCount, __manual, __manualRoles, __markDiagramDirty, __matchSelectorByText, __migratePotentialPoints, __mirrorContacts, __mode, __normThemeHex, __normalizePotentialSourceAttrs, __openPropsFor, __paintButton, __paintButtonAll, __paintIoModules, __paintPotentialStatic, __paintPowerPath, __parseCrossReferenceTokens, __pdpMigrateLog, __plcRunning, __plcSignalState, __pointerStatusInit, __portOnCell, __portPairOf, __potentialLabelOf, __preciseEdgeRubberband, __previewEdges, __propagatePower, __rebuildFullTagText, __recentPlacements, __refreshButtonRoles, __refreshGhostAutoConnect, __refreshSwitchRoles, __refreshSymbolLibraryDialog, __resolveBySignal, __resolveSignalCell, __runMode, __safeRouterStats, __scChordState, __setBtnPressed, __sheetRejectMessage, __snapPdpToWire, __sortPortsForDisplay, __supplyGroups, __suppressDirtyNotify, __suppressLabelPosPersist, __suppressPlacementAutoConnect, __switchForChannel, __switchGates, __switchStates, __symbolKindOf, __symbolNameFallback, __syncChannelInputs, __syncContactsToCoils, __syncMotorGear, __viewer, __wireRoutingLastStats, __writeSignalToPlc, __xrefClickInstalled, __xrefInstallerHooked, _bgLayerSeq, _blockPlacementClick, _contactImageTimer, _crossingLineOpts, _crossingLineSession, _currentGridColor1, _currentGridColor2, _currentGridDotColor, _currentGridType, _designatorCounters, _ghostCell, _ghostTabCount, _glandEdit, _isGridVisible, _isPortVisible, _lastMouseLocal, _lastPlacedType, _pendingCableFrom, _pendingComponentType, _pendingGlandSide, _pinPickList, _pinPickTarget, _showCrosshair, _suppressLayerAutoAssign, _suppressNextPlacementClick, _suppressScaleBind, _symbolTypesStamped, _terminalCounter, _wireLabelDraggable, adaptAllCellColorsToTheme, adaptCellColorsToTheme, adaptEdgeLabelColorsToTheme, addEdgeVertexAt, addPickedPin, applyAiGeneratedDiagram111, applyCabinetTypeToCell, applyCornerDirection, applyGlandPreset, applyGridBackground, applyManualState, applyNodeVisualTransform, applyPortLabelPlacement, applyPortLineColor, applyPortVisualScale, applyPotentialColors, applyProjectCrossRefs, applyTNodeDirection, applyTerminalDirection, applyWireIronRules, applyWireLabel, applyWireLabelHighlight, applyWireRoutingToAll, assignChannelToDistributedPlc, attachInlineSymbolToWire, autoConnectAfterManualAlign, autoConnectComponentPorts, autoConnectInterruptionPoint, autoPositionWireLabel, breakWireWithTNode, buildGlandGroup, buildGridConfig, cableCoreCount, cableDefinitionText, cableDefinitionWorldLine, cableSectionPart, cableWireAxisOf, cancelCableDefinitionLine, cancelCrossingLine, cancelDrawPrimitive, cancelPendingComponent, cancelTerminalCrossingLine, cellHasRectShell, clampAlong, clearAllPotentials, clearPendingCableFrom, clearTableMacroContext, collectCurrentPageIndex, collectWireCrossings, connectCableBetween, copySelectedCells, createCableDefinitionByLine, createJunctionDotAt, createTerminalsByCrossingLine, defaultCableRotFor, dropOffAxisInterruptionWires, edgeWorldPolyline, editCableDefinition, editEdgeLabelAtPoint, emitCellSelection, ensureGlandGroup, ensureNodeBaseData, enterPortPickMode, exportPickedPins, finalizePlacementGhost, getCablePresets, getCellVariant, getComponentCrossRef, getEdgeLabelPos, getEplanPathNumber, getGlandCounts, getGridStep, getLineSegmentsIntersection, getPanelDeviceMapping, getPortWorldInfo, getPotentialLabel, getPotentialStroke, getSelectedNodeCells, getSymbolHoverName, getTableFormGeom, getTableFormInfo, getTableMacroContext, getTerminalPotential, getWireRoutingMode, glandLayoutPositions, glandPortSide, graph, handleEplanSymbolDblClick, hardReloadFrontend, hasCableDefinitionLines, hasClipboardData, hasTableMacro, hideCadContextMenu, hideFixedCabinetPorts, highlightGlandPort, hydrateCornerDirection, hydrateTNodeDirection, hydrateTerminalDirection, inferCableForNodes, installEplanObstacleExclusionRouter, interruptionAxisCheck, interruptionAxisOf, isBackgroundSelectable, isBackgroundSymbol, isCableDefinitionLine, isCableEdge, isContentScalable, isGlandPort, isLightCanvasTheme, isRectBodySymbol, isRectElement, isWireLabelDraggable, lastSelectedCell, layoutGlandSide, loadDiagram111, manhattanWireArgs, manhattanWireRouter, materializeWireBendVertices, mergeCellData, migrateInterruptionPoint, migrateModulePortLabels, moveGlandPort, nextComponentZIndex, nextWireNumber, nextWireNumberForCurrentPage, nodeVisualState, normalizeComponentScale, normalizeInterruptionDirection, normalizePanelPlateAttrs, normalizePotential, normalizeWireStyle, notifyWpfNodeUpdated, openSymbolLibraryDialog, paintCableDefinition, pasteClipboardCells, pickGlandAt, pickGlandPortFor, portVisualScale, potentialThemeColor, pressButton, rebaseDirectionGeometry, redrawGrid, refreshAllCableDefinitionLines, refreshEplanObstacleExclusions, refreshPortLabelPlacement, relayoutGlandsForNode, removeDanglingEdges, removeEdgeVertexNear, removePlacementGhost, removeWireLabel, requestAnimationFrame, resizeComponent, resolveContentGroup, resolveTableMacros, resolveThemeColor, rotateByTab, rotateCableDefinition, rotateContact, rotateCorner, rotateDiagonalCrossJoint, rotateInterruptionPoint, rotateJumperMarker, rotatePilotLight, rotateRelayCoil, rotateSplitterCross, rotateSplitterT, rotateTNode, rotateTerminal, scheduleCableDefinitionRefresh, scheduleJunctionUpdate, scheduleNodeVisualRefresh, schedulePotentialUpdate, selectAllCanvasCells, setCableDefinitionRot, setCellRotation, setCellViewClass, setCrosshairColor, setDiagramMode, setGlandEditMode, setGlandPortsForSide, setPortCircleRadius, setSelectorPosition, setSwitchClosed, setTableCellText, setTableFormData, setThemedStrokeAttr, setWireLabelDraggable, snapToGridStep, spawnPlacementGhost, splitWireAtPoint, stampSymbolTypes, startCrossingLine, sweepMagnetHighlights, sweepWireLabelHighlight, syncCableDefNameplate, syncPortArgsFromBase, syncSelectionBoxHitTest, syncWireSnapRadius, tableCellFromLocalPoint, toggleCrosshair, updateCableIntersections, updateCellDisplayProps, updateCellFunctionText, updateCellParts, updateCellPortConfig, updateCellPortNames, updateCellStructure, updateComponentLiveState, updateInterruptionRef, updatePotentialPoint, wireAxisAtPoint, wireIronApplies, wrapMarkupWithContentGroup, writeDirectGeometry, zIndexState, zoomToFitAndSync
```
