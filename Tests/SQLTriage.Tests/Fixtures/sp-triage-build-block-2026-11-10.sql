	/* BEGIN GENERATED: sql-build-catalogue (scripts/generate-sp-triage-build-table.py, run by scripts/update-build-catalogue.py); do not edit by hand */
	DECLARE @SupportList TABLE
	(
		VersionLabel [NVARCHAR] (20)
		, Major [INT]
		, Minor [INT]
		, MainstreamEnds [DATE]
		, ExtendedEnds [DATE]
		, CatalogueDate [DATE]
	);
	INSERT INTO @SupportList (VersionLabel, Major, Minor, MainstreamEnds, ExtendedEnds, CatalogueDate) VALUES (N'2008', 10, 0, '2014-07-08', '2019-07-09', '2026-11-10');
	INSERT INTO @SupportList (VersionLabel, Major, Minor, MainstreamEnds, ExtendedEnds, CatalogueDate) VALUES (N'2008 R2', 10, 50, '2014-07-08', '2019-07-09', '2026-11-10');
	INSERT INTO @SupportList (VersionLabel, Major, Minor, MainstreamEnds, ExtendedEnds, CatalogueDate) VALUES (N'2016', 13, 0, '2021-07-13', '2026-07-14', '2026-11-10');
	INSERT INTO @SupportList (VersionLabel, Major, Minor, MainstreamEnds, ExtendedEnds, CatalogueDate) VALUES (N'2017', 14, 0, '2022-10-11', '2027-10-12', '2026-11-10');
	INSERT INTO @SupportList (VersionLabel, Major, Minor, MainstreamEnds, ExtendedEnds, CatalogueDate) VALUES (N'2022', 16, 0, '2028-01-11', '2033-01-11', '2026-11-10');
	INSERT INTO @SupportList (VersionLabel, Major, Minor, MainstreamEnds, ExtendedEnds, CatalogueDate) VALUES (N'2025', 17, 0, '2031-01-06', '2036-01-06', '2026-11-10');
	/* END GENERATED: sql-build-catalogue */
