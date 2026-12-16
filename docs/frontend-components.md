# Frontend Components

Reusable components and feature modules — the conventions, compositions and gotchas that reading the file will
not tell you. Props interfaces are deliberately not mirrored here; open the component.
Architecture overview: [frontend.md](frontend.md). A new drawer, modal or fullscreen overlay starts from the
checklist in [frontend-state.md → Overlays](frontend-state.md#overlays).

[Все разделы фронтенда](frontend/README.md)

## [Layout & tables](frontend/navigation.md#layout--tables)

### [`MainAppBar`](frontend/navigation.md#mainappbar)

### [Seasonal decorations](frontend/navigation.md#seasonal-decorations)

### [`AppEvents` calendar highlights](frontend/navigation.md#appevents-calendar-highlights)

### [`GlobalSearchModal`](frontend/navigation.md#globalsearchmodal)

### [`MainNavDrawer`](frontend/navigation.md#mainnavdrawer)

### [`SidebarLayout`](frontend/navigation.md#sidebarlayout)

#### [`SidebarNavTree`](frontend/navigation.md#sidebarnavtree)

### [Nav routes](frontend/navigation.md#nav-routes)

### [`AppBreadcrumbs`](frontend/navigation.md#appbreadcrumbs)

### [`PageTitle`](frontend/navigation.md#pagetitle)

### [`DataTableContainer`](frontend/tables.md#datatablecontainer)

### [`TableColumnsButton` / `useTableColumns`](frontend/tables.md#tablecolumnsbutton--usetablecolumns)

### [`LinkTableRow`](frontend/tables.md#linktablerow)

### [`SelectionTableCell`](frontend/tables.md#selectiontablecell)

### [`NotesTableCell`](frontend/tables.md#notestablecell)

### [`RouteFallback`](frontend/loading.md#routefallback)

### [`LoadingOverlay`](frontend/loading.md#loadingoverlay)

### [`FiltersBar`](frontend/lists.md#filtersbar)

### [`StatusTabs`](frontend/lists.md#statustabs)

### [`BulkBar`](frontend/lists.md#bulkbar)

### [`useDocumentBulkTransitions`](frontend/lists.md#usedocumentbulktransitions)

### [`OptionCount`](frontend/lists.md#optioncount)

### [`SkeletonFade`](frontend/lists.md#skeletonfade)

### [`TableInfoBar`](frontend/lists.md#tableinfobar)

### [`SearchInput`, `SelectAllHeader`, `InfoRow`, `TableRowLoader`, `TableRowEmpty`, `PageGenericHeader`](frontend/lists.md#searchinput-selectallheader-inforow-tablerowloader-tablerowempty-pagegenericheader)

### [`HoverActionLink`](frontend/shared.md#hoveractionlink)

### [`CopyableText`](frontend/shared.md#copyabletext)

### [`WarehouseChip`, `UserChip`](frontend/shared.md#warehousechip-userchip)

### [`UserAvatar`](frontend/shared.md#useravatar)

### [`ViewableUserAvatar`](frontend/shared.md#viewableuseravatar)

## [Placeholders & errors](frontend/shared.md#placeholders--errors)

### [`QueryErrorHandler`](frontend/shared.md#queryerrorhandler)

### [`ConfirmDialog`](frontend/shared.md#confirmdialog)

## [Catalog](frontend/catalog.md#catalog)

### [`features/catalog/catalogItemTypes.ts`](frontend/catalog.md#featurescatalogcatalogitemtypests)

### [`CatalogItemDrawer`](frontend/catalog.md#catalogitemdrawer)

### [`CatalogLabelsPrintDialog`](frontend/catalog.md#cataloglabelsprintdialog)

### [`CatalogItemDrawerHost`](frontend/catalog.md#catalogitemdrawerhost)

### [`CatalogItemLink`](frontend/catalog.md#catalogitemlink)

### [`CatalogItemTypeChip`](frontend/catalog.md#catalogitemtypechip)

### [`CatalogTypesFilter` / `CatalogTagsFilter`](frontend/catalog.md#catalogtypesfilter--catalogtagsfilter)

### [`CatalogItemsSelect`](frontend/catalog.md#catalogitemsselect)

### [`SearchWithItemsInput`](frontend/catalog.md#searchwithitemsinput)

## [Forecast](frontend/forecast.md#forecast)

### [`StockForecastChip`](frontend/forecast.md#stockforecastchip)

### [`ForecastBasePage`](frontend/forecast.md#forecastbasepage)

### [`StockForecastSettingsDialog` / `StockWarningOverrideDialog`](frontend/forecast.md#stockforecastsettingsdialog--stockwarningoverridedialog)

## [Analytics](frontend/forecast.md#analytics)

### [`AnalyticsSettingsDialog`](frontend/forecast.md#analyticssettingsdialog)

### [Shared analytics pieces](frontend/forecast.md#shared-analytics-pieces)

## [Files](frontend/files.md#files)

### [The files subsystem (`components/files/`)](frontend/files.md#the-files-subsystem-componentsfiles)

### [`FileImage`](frontend/files.md#fileimage)

### [`FileViewerModal`](frontend/files.md#fileviewermodal)

## [Marketplace](frontend/marketplace.md#marketplace)

### [`marketplaceUtils`](frontend/marketplace.md#marketplaceutils)

### [Chips and alerts](frontend/marketplace.md#chips-and-alerts)

### [`CardImage`](frontend/marketplace.md#cardimage)

## [Organizations](frontend/marketplace.md#organizations)

### [`OrganizationsSelect`](frontend/marketplace.md#organizationsselect)

## [Document tags (`src/components/tags/`)](frontend/marketplace.md#document-tags-srccomponentstags)

### [Tag filters (`TagFilterAutocomplete`)](frontend/marketplace.md#tag-filters-tagfilterautocomplete)

## [Orders](frontend/orders.md#orders)

### [`OrdersListPage` slots](frontend/orders.md#orderslistpage-slots)

### [`OrderCompositionPreview`](frontend/orders.md#ordercompositionpreview)

### [`OrderCompositionSummaryDialog`](frontend/orders.md#ordercompositionsummarydialog)

### [`useAssemblyCheckAction`](frontend/orders.md#useassemblycheckaction)

### [`src/components/orders/marketplace/`](frontend/fulfillment.md#srccomponentsordersmarketplace)

### [`FulfillmentsDrawer`](frontend/fulfillment.md#fulfillmentsdrawer)

### [`OrdersAssemblyPage` accordions](frontend/fulfillment.md#ordersassemblypage-accordions)

### [`OrdersAssemblyPage` grouping](frontend/fulfillment.md#ordersassemblypage-grouping)

### [`components/marketplace/MarketplaceAccountChip`](frontend/fulfillment.md#componentsmarketplacemarketplaceaccountchip)

### [`components/marketplace/MarketplaceAccountPicker`](frontend/fulfillment.md#componentsmarketplacemarketplaceaccountpicker)

## [Warehouse & scanning](frontend/warehouse.md#warehouse--scanning)

### [`WarehousesSelect`](frontend/warehouse.md#warehousesselect)

### [`features/warehouse/`](frontend/warehouse.md#featureswarehouse)

### [`SortableNodeTree`](frontend/warehouse.md#sortablenodetree)

### [`ScannerBlock`](frontend/warehouse.md#scannerblock)

### [`StorageNodePickerContent`](frontend/warehouse.md#storagenodepickercontent)

### [`useNodeItemCount(nodeId, catalogItemId)`](frontend/warehouse.md#usenodeitemcountnodeid-catalogitemid)

### [`useDefaultStorageNode(warehouseId, enabled?)`](frontend/warehouse.md#usedefaultstoragenodewarehouseid-enabled)

## [Forms](frontend/forms.md#forms)

### [`FormTextField`](frontend/forms.md#formtextfield)

### [`TextFieldWithScanner`](frontend/forms.md#textfieldwithscanner)

### [`FormTimeZoneField`](frontend/forms.md#formtimezonefield)

### [`DateField`](frontend/forms.md#datefield)

### [`ClampedIntegerField`](frontend/forms.md#clampedintegerfield)
