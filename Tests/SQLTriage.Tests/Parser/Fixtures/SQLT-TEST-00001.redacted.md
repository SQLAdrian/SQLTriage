---
id: SQLT-TEST-00001
display_id: ST-9001
title: "Synthetic check for the free redaction tests"
category: Security
severity: High
priority: P2
source:
  framework: sp_Blitz
  ref: "96"
  url: https://example.invalid/check
applicability:
  min_version: null
  engine_editions: [SqlServer, ManagedInstance]
  scope: instance
  requires_feature: agent
  excludes_databases: [tempdb]
result_contract: verdict
framework_mappings:
- framework: CIS Controls v8
  control_id: "4.1"
  control_name: "Secure configuration"
  mapping_type: direct
  benchmark_version: "8.0"
- {framework: "FISMA", control_id: "CP-9", control_name: "System Backup", mapping_type: related}
tags: [SYNTHETIC, TEST]
remediation_effort_hours: 1.5
provenance: community
tier: community
bad: 3
---

## Intent
Synthetic intent. It mentions remediation effort in prose, which the free profile keeps.

### A sub-heading inside Intent
Kept with its section.

**Attribution:** Synthetic attribution line for the census.

## Business Impact
Synthetic business impact.

## Query
```sql
-- the next line looks like a heading but sits inside the fence
## not a heading
SELECT 'PASS' AS result, 'synthetic' AS message, 0 AS [count];
```

