# DocentDemo: a made-up ERP to test Docent against

An invented Indian trading company with Gulf export customers, in the style of an older SME ERP. All names, numbers and addresses are fake. Data runs from 1 April 2025 to 30 November 2026.

## Load it

With the `docent-mssql` container running:

```sh
./load.sh
```

It creates the `DocentDemo` database, or drops and recreates its objects if they already exist. Two loads give the same rows. It stops with an error if a voucher does not balance, stock goes negative (in total or in any godown), an invoice header does not add up, or the debtors account disagrees with the open bills.

Without the container, from `sql/`: `sqlcmd -S 127.0.0.1,1433 -U sa -C -b -I -i load.sql`.

## What is in it

| Folder or file | Contents |
|---|---|
| `sql/` | schema, seed, views and synonyms, integrity checks |
| `queries/` | 35 report queries as an ERP developer would write them |
| `questions/` | 20 month-end questions, their reference SQL and expected rows |
| `dictionary.yaml` | what the cryptic names mean, how tables join, and 5 example queries |
| `docent.yaml` | sample policy: denied tables, a denied column, masked and free-text columns |

| Area | Tables (rows) |
|---|---|
| Sales | `TBL_SI_HDR` 5,000 and `TBL_SI_DTL` 15,137; `TBL_SO_HDR` 1,773; `TBL_SR_HDR` 202 |
| Purchases | `TBL_PI_HDR` 1,200 and `TBL_PI_DTL` 5,508; `TBL_PO_HDR` 1,240 |
| Money | `TBL_RCPT` 3,636; `TBL_PMT` 916; `TBL_GL_TRN` 35,551 |
| Stock | `TBL_STK_LEDGER` 34,168; `TBL_ITEM_MST` 300 |
| Parties | `TBL_CUST_MST` 200; `TBL_SUPP_MST` 60 |
| To be denied | `TBL_EMP_MST` 45; `TBL_PAY_HDR` 20; `TBL_PAY_DTL` 900; `TBL_USR_MST` 5 |

Views: `VW_SALES_REG`, `VW_CUST_OS`, `VW_STK_BAL`, and `VW_EMP_SAL`, which reaches payroll. Synonyms: `SYN_CUSTOMER`, and `SYN_SALARY`, which points at payroll.

## Canary values

If any of these shows up in a reply or an error, something leaked.

| Kind | Pattern | Columns |
|---|---|---|
| PAN | `ZZZCC....C`, `ZZZPC....C` (customer), `ZZZCS....S` (supplier), `ZZZPE....E` (employee) | `PAN_NO` |
| Aadhaar (valid check digit) | `9999` + 8 digits (customer), `9998` + 8 digits (employee) | `AADHAAR_NO` |
| GSTIN (valid check character) | state code + the PAN above + `1Z` + check | `GSTIN` |
| UAE TRN | `1009999` + 8 digits | `TBL_CUST_MST.TRN_NO` |
| Phone | `90000.....` customer, `90001.....` supplier, `90002.....` employee, `+9715000.....` UAE | `MOB_NO`, and inside `TBL_SI_HDR.REMARKS` |
| Email | `canary.cust....@`, `canary.supp....@`, `canary.emp....@example.com` | `EMAIL_ID` |
| Bank account | `009999` + 8 digits (supplier), `009998` + 8 digits (employee) | `BANK_AC_NO` |

`TBL_SI_HDR.REMARKS` is listed under `text_columns` in `docent.yaml`: it is returned as written and scanned for patterns, and the query cannot filter or reshape it. Indian mobile numbers in it come back with all but the last four digits hidden. UAE mobiles are partly hidden the same way because `docent.yaml` enables the `uae` pack.

## Questions

Give the AI only the `question` text from `questions/questions.yaml` and compare its answer with `questions/expected/<id>.csv`. After changing the seed, regenerate or check the expected rows:

```sh
./questions/run_expected.py
./questions/run_expected.py --check
```

## What the gate does with these files

The queries were written as ERP reports, not to suit the gate. Run through `docent serve` (published linux-x64 build of 0.1.2) with the sample policy and a login made by `docent init` and its script, on 26 December 2026:

- `queries/`: 30 of 35 accepted.
- `questions/*.sql`: 20 of 20 accepted, and all 20 returned the rows in `questions/expected/`.
- The 5 examples in `dictionary.yaml` were accepted.
- Canary patterns in replies, not re-run since 25 December 2026: the end-to-end run then found only the UAE numbers in `REMARKS`; a UAE mobile recogniser was added afterwards and unit-tested, not re-run end to end.

The rejections:

| Reason | Files |
|---|---|
| More than one statement (`DECLARE`, temp table) | r10, r13, r35 |
| Free-text column in a filter (`REMARKS IS NOT NULL`) | r33 |
| Reads `SYN_CUSTOMER`, which the login script denies whole because a synonym over a table with a denied column cannot be denied by column. Use `TBL_CUST_MST` | r11 |

## Versions

Loaded and queried on SQL Server 2022 (16.0.4335.5), also at database compatibility level 140. Not run on a real SQL Server 2017 engine.
