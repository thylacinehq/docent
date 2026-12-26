/* Deterministic seed: every "random" value is a SHA2 hash of a row number, so two loads give the same rows.
   All names, numbers and addresses are invented. Values in PII columns are leak-test canaries. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
CREATE OR ALTER FUNCTION dbo.ZZ_RND (@n int, @salt varchar(30)) RETURNS int AS
BEGIN
    RETURN CONVERT(int, CONVERT(binary(3), HASHBYTES('SHA2_256', CONCAT(@salt, ':', @n))));
END
GO
/* Aadhaar check digit (Verhoeff), so recognisers that validate it still match the canaries */
CREATE OR ALTER FUNCTION dbo.ZZ_VERHOEFF (@s varchar(20)) RETURNS char(1) AS
BEGIN
    DECLARE @d char(100) = '0123456789123406789523401789563401289567401239567859876043216598710432765982104387659321049876543210';
    DECLARE @p char(80)  = '01234567891576283094580379614289160435279453126870428657390127938064157046913258';
    DECLARE @c int = 0, @i int = 1, @len int = LEN(@s), @dig int, @pv int;
    WHILE @i <= @len
    BEGIN
        SET @dig = CAST(SUBSTRING(@s, @len - @i + 1, 1) AS int);
        SET @pv  = CAST(SUBSTRING(@p, (@i % 8) * 10 + @dig + 1, 1) AS int);
        SET @c   = CAST(SUBSTRING(@d, @c * 10 + @pv + 1, 1) AS int);
        SET @i  += 1;
    END
    RETURN SUBSTRING('0432156789', @c + 1, 1);
END
GO
/* GSTIN check character (mod 36) */
CREATE OR ALTER FUNCTION dbo.ZZ_GSTCHK (@s varchar(14)) RETURNS char(1) AS
BEGIN
    DECLARE @a char(36) = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ';
    DECLARE @i int = 1, @sum int = 0, @prod int;
    WHILE @i <= 14
    BEGIN
        SET @prod = (CHARINDEX(SUBSTRING(@s, @i, 1), @a) - 1) * CASE WHEN @i % 2 = 0 THEN 2 ELSE 1 END;
        SET @sum += @prod / 36 + @prod % 36;
        SET @i += 1;
    END
    RETURN SUBSTRING(@a, (36 - @sum % 36) % 36 + 1, 1);
END
GO
CREATE TABLE #N (N int NOT NULL PRIMARY KEY);
WITH d AS (SELECT v FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) t(v))
INSERT #N (N)
SELECT a.v + 10*b.v + 100*c.v + 1000*d1.v + 1
FROM d a CROSS JOIN d b CROSS JOIN d c CROSS JOIN d d1;

/* ---------- small masters ---------- */
INSERT dbo.TBL_STATE_MST VALUES
 ('32',N'Kerala'),('33',N'Tamil Nadu'),('29',N'Karnataka'),('27',N'Maharashtra'),('24',N'Gujarat'),('07',N'Delhi'),('96',N'Outside India');
INSERT dbo.TBL_ACC_GRP VALUES
 (1,N'Cash and Bank','A'),(2,N'Sundry Debtors','A'),(3,N'Duties Recoverable','A'),(4,N'Stock','A'),
 (5,N'Sundry Creditors','L'),(6,N'Duties Payable','L'),(7,N'Capital','L'),(8,N'Current Liabilities','L'),
 (9,N'Sales','I'),(10,N'Purchases','E'),(11,N'Indirect Expenses','E');
INSERT dbo.TBL_ACC_MST VALUES
 (1001,N'Cash in Hand',1),(1002,N'Current Account - Demo Bank',1),(1100,N'Sundry Debtors',2),
 (1301,N'Input CGST',3),(1302,N'Input SGST',3),(1303,N'Input IGST',3),(1400,N'Opening Stock',4),
 (2001,N'Sundry Creditors',5),(2101,N'Output CGST',6),(2102,N'Output SGST',6),(2103,N'Output IGST',6),
 (2201,N'PF Payable',8),(3001,N'Capital Account',7),
 (4001,N'Sales - Domestic',9),(4002,N'Sales - Export',9),(4003,N'Sales Returns',9),(5001,N'Purchases',10),
 (5100,N'Salaries and Wages',11),(5101,N'Godown Rent',11),(5102,N'Electricity',11),(5999,N'Round Off',11);
INSERT dbo.TBL_SMAN_MST VALUES
 (1,N'Anil Varma',1.00),(2,N'Beena Thomas',1.00),(3,N'Faisal Rahman',1.50),(4,N'Girish Nair',1.00),
 (5,N'Jaya Menon',0.75),(6,N'Kiran Shetty',1.25),(7,N'Manoj Pillai',1.00),(8,N'Sajid Ali',2.00);
INSERT dbo.TBL_WH_MST VALUES (1,N'Main Godown'),(2,N'City Godown'),(3,N'Port Godown');
INSERT dbo.TBL_ITEM_GRP VALUES
 (1,N'Wires and Cables'),(2,N'Switchgear'),(3,N'Lighting'),(4,N'Fans'),(5,N'PVC Pipes'),
 (6,N'Fittings'),(7,N'Pumps'),(8,N'Paints'),(9,N'Hand Tools'),(10,N'Safety Items');

/* ---------- suppliers ---------- */
INSERT dbo.TBL_SUPP_MST (SUPP_ID,SUPP_CD,SUPP_NM,CONT_PERSON,CITY,ST_CD,GSTIN,PAN_NO,MOB_NO,EMAIL_ID,BANK_AC_NO,IFSC_CD,CR_DAYS)
SELECT n.N, CONCAT('S', RIGHT(CONCAT('000', n.N), 4)),
       CONCAT(CHOOSE((n.N-1)%10+1,N'Apex',N'Bharat',N'Coastal',N'Deccan',N'Eastern',N'Falcon',N'Galaxy',N'Highland',N'Indus',N'Jubilee'), N' ',
              CHOOSE((n.N-1)/10+1,N'Industries',N'Polymers',N'Electricals',N'Metals',N'Agencies',N'Distributors'), N' Pvt Ltd'),
       CONCAT(CHOOSE(dbo.ZZ_RND(n.N,'sfn')%8+1,N'Ramesh',N'Suresh',N'Divya',N'Imran',N'Lakshmi',N'Joseph',N'Priya',N'Vivek'), N' ',
              CHOOSE(dbo.ZZ_RND(n.N,'sln')%6+1,N'Kumar',N'Iyer',N'Shah',N'Das',N'Kurian',N'Reddy')),
       CHOOSE(x.st,N'Kochi',N'Coimbatore',N'Bengaluru',N'Mumbai'),
       x.stcd,
       g.g + dbo.ZZ_GSTCHK(g.g), p.pan,
       CONCAT('90001', RIGHT(CONCAT('0000', n.N), 5)),
       CONCAT('canary.supp', RIGHT(CONCAT('000', n.N), 4), '@example.com'),
       CONCAT('009999', RIGHT(CONCAT('00000000', n.N), 8)), 'ZZZZ0000999',
       CHOOSE(dbo.ZZ_RND(n.N,'scr')%3+1,30,45,60)
FROM #N n
CROSS APPLY (SELECT CASE WHEN n.N%2=0 THEN 1 ELSE 2+dbo.ZZ_RND(n.N,'sst')%3 END AS st) s0
CROSS APPLY (SELECT s0.st, CHOOSE(s0.st,'32','33','29','27') AS stcd) x
CROSS APPLY (SELECT CAST(CONCAT('ZZZCS', RIGHT(CONCAT('000', n.N), 4), 'S') AS varchar(10)) AS pan) p
CROSS APPLY (SELECT CAST(CONCAT(x.stcd, p.pan, '1Z') AS varchar(14)) AS g) g
WHERE n.N <= 60;

/* ---------- customers: 1-180 India, 181-200 UAE ---------- */
INSERT dbo.TBL_CUST_MST (CUST_ID,CUST_CD,CUST_NM,CONT_PERSON,ADDR1,CITY,ST_CD,GSTIN,TRN_NO,PAN_NO,AADHAAR_NO,MOB_NO,EMAIL_ID,CR_LMT,CR_DAYS,SMAN_ID,ACTIVE_FLG)
SELECT n.N, CONCAT('C', RIGHT(CONCAT('000', n.N), 4)),
       CONCAT(CHOOSE((n.N-1)%20+1,N'Sree Ganesh',N'Al Noor',N'St Mary',N'New India',N'Malabar',N'Royal',N'Sunrise',N'National',N'Crescent',N'Green Valley',
                                  N'Lakshmi',N'Metro',N'Classic',N'Seven Star',N'Unity',N'Pioneer',N'Golden',N'Supreme',N'Modern',N'Hill View'), N' ',
              CHOOSE((n.N-1)/20+1,N'Traders',N'Electricals',N'Hardwares',N'Agencies',N'Enterprises',N'Stores',N'Builders',N'Associates',N'Marketing',N'Trading LLC')),
       CONCAT(CHOOSE(dbo.ZZ_RND(n.N,'cfn')%8+1,N'Arun',N'Nisha',N'Shameer',N'George',N'Meera',N'Rahul',N'Fathima',N'Vinod'), N' ',
              CHOOSE(dbo.ZZ_RND(n.N,'cln')%6+1,N'Nambiar',N'Mathew',N'Basheer',N'Krishnan',N'Joshi',N'Pai')),
       CONCAT(N'Door ', dbo.ZZ_RND(n.N,'door')%900+100, N', Market Road'),
       CASE x.stcd WHEN '32' THEN CHOOSE(dbo.ZZ_RND(n.N,'city')%5+1,N'Kochi',N'Thrissur',N'Kozhikode',N'Kollam',N'Kannur')
                   WHEN '33' THEN N'Chennai' WHEN '29' THEN N'Mangaluru' WHEN '27' THEN N'Pune' WHEN '24' THEN N'Surat'
                   WHEN '07' THEN N'New Delhi' ELSE CHOOSE(n.N%3+1,N'Dubai',N'Sharjah',N'Abu Dhabi') END,
       x.stcd,
       CASE WHEN x.stcd <> '96' AND n.N%10 <> 0 THEN g.g + dbo.ZZ_GSTCHK(g.g) END,
       CASE WHEN x.stcd = '96' THEN CONCAT('1009999', RIGHT(CONCAT('0000000', n.N), 8)) END,
       CASE WHEN x.stcd <> '96' THEN p.pan END,
       CASE WHEN x.stcd <> '96' AND n.N%5 = 0 THEN a.a + dbo.ZZ_VERHOEFF(a.a) END,
       CASE WHEN x.stcd = '96' THEN CONCAT('+9715000', RIGHT(CONCAT('0000', n.N), 5)) ELSE CONCAT('90000', RIGHT(CONCAT('0000', n.N), 5)) END,
       CONCAT('canary.cust', RIGHT(CONCAT('000', n.N), 4), '@example.com'),
       CHOOSE(dbo.ZZ_RND(n.N,'crl')%4+1, 100000, 250000, 500000, 1000000),
       CHOOSE(dbo.ZZ_RND(n.N,'crd')%4+1, 15, 30, 45, 60),
       dbo.ZZ_RND(n.N,'sman')%8+1,
       CASE WHEN n.N%33=0 THEN 'N' ELSE 'Y' END
FROM #N n
CROSS APPLY (SELECT CAST(CASE WHEN n.N > 180 THEN '96' WHEN dbo.ZZ_RND(n.N,'cst')%100 < 60 THEN '32'
                         ELSE CHOOSE(dbo.ZZ_RND(n.N,'cst2')%5+1,'33','29','27','24','07') END AS char(2)) AS stcd) x
CROSS APPLY (SELECT CAST(CONCAT('ZZZ', CASE WHEN n.N%5=0 THEN 'P' ELSE 'C' END, 'C', RIGHT(CONCAT('000', n.N), 4), 'C') AS varchar(10)) AS pan) p
CROSS APPLY (SELECT CAST(CONCAT(x.stcd, p.pan, '1Z') AS varchar(14)) AS g) g
CROSS APPLY (SELECT CAST(CONCAT('9999', RIGHT(CONCAT('000000', n.N), 7)) AS varchar(11)) AS a) a
WHERE n.N <= 200;

/* ---------- items ---------- */
INSERT dbo.TBL_ITEM_MST (ITEM_ID,ITEM_CD,ITEM_NM,GRP_ID,UOM,HSN_CD,GST_PER,PUR_RT,SAL_RT,REORD_LVL,SUPP_ID)
SELECT n.N, CONCAT('IT', RIGHT(CONCAT('0000', n.N), 5)),
       CONCAT(CHOOSE(g.g,N'Cable',N'MCB',N'LED Lamp',N'Ceiling Fan',N'PVC Pipe',N'Elbow Fitting',N'Monoblock Pump',N'Emulsion Paint',N'Spanner Set',N'Safety Helmet'),
              N' ', CHOOSE((n.N-1)/100+1,N'Std',N'Premium',N'Heavy'), N' ', (n.N-1)/10+1),
       g.g,
       CHOOSE(g.g,'MTR','NOS','NOS','NOS','MTR','NOS','NOS','LTR','SET','NOS'),
       CHOOSE(g.g,'8544','8536','8539','8414','3917','3917','8413','3209','8204','6506'),
       CHOOSE(g.g,18,18,12,18,18,12,5,28,18,5),
       r.pur,
       CAST(ROUND(r.pur * (CASE WHEN n.N%47=0 THEN 103 ELSE 112 + dbo.ZZ_RND(n.N,'mk')%34 END) / 100.0, 2) AS decimal(18,2)),
       dbo.ZZ_RND(n.N,'reo')%150 + 10,
       (n.N-1)%60+1
FROM #N n
CROSS APPLY (SELECT (n.N-1)%10+1 AS g) g
CROSS APPLY (SELECT CAST(dbo.ZZ_RND(n.N,'pur')%1950 + 50 AS decimal(18,2)) AS pur) r
WHERE n.N <= 300;

/* ---------- sales invoices (5000, Apr 2025 to Nov 2026) ---------- */
SELECT n.N AS SI_ID,
       DATEADD(day, (n.N-1)*609/5000, CAST('20250401' AS datetime)) AS SI_DT,
       1 + ((CASE WHEN r.a < r.b THEN r.a ELSE r.b END) * 77) % 200 AS CUST_ID,
       CASE WHEN dbo.ZZ_RND(n.N,'can')%40 = 0 THEN 'Y' ELSE 'N' END AS CANCEL_FLG,
       dbo.ZZ_RND(n.N,'nl')%5 + 1 AS NL
INTO #SI
FROM #N n
CROSS APPLY (SELECT dbo.ZZ_RND(n.N,'ca')%200 AS a, dbo.ZZ_RND(n.N,'cb')%200 AS b) r
WHERE n.N <= 5000;

SELECT s.SI_ID, l.N AS LN_NO, i.ITEM_ID,
       CAST(q.qty AS decimal(18,3)) AS QTY,
       CAST(ROUND(i.SAL_RT * (95 + dbo.ZZ_RND(s.SI_ID*10+l.N,'rt')%11) / 100.0 * (1 + DATEDIFF(month,'20250401',s.SI_DT)*0.004), 2) AS decimal(18,2)) AS RATE,
       CAST(CHOOSE(dbo.ZZ_RND(s.SI_ID*10+l.N,'dis')%6+1,0,0,0,0,2,5) AS decimal(5,2)) AS DISC_PER,
       CAST(CASE WHEN c.ST_CD='96' THEN 0 ELSE i.GST_PER END AS decimal(5,2)) AS GST_PER,
       CAST(ROUND(i.PUR_RT * (1 + DATEDIFF(month,'20250401',s.SI_DT)*0.004), 2) AS decimal(18,2)) AS COST_RT
INTO #SL
FROM #SI s
JOIN #N l ON l.N <= s.NL
CROSS APPLY (SELECT dbo.ZZ_RND(s.SI_ID*10+l.N,'item')%300+1 AS item_id, dbo.ZZ_RND(s.SI_ID*10+l.N,'qty')%20+1 AS qty) q
JOIN dbo.TBL_ITEM_MST i ON i.ITEM_ID = q.item_id
JOIN dbo.TBL_CUST_MST c ON c.CUST_ID = s.CUST_ID;

SELECT SI_ID, LN_NO, ITEM_ID, QTY, RATE, DISC_PER, t.taxbl AS TAXBL_AMT, GST_PER,
       CAST(ROUND(t.taxbl * GST_PER / 100, 2) AS decimal(18,2)) AS TAX_AMT, COST_RT
INTO #SD
FROM #SL
CROSS APPLY (SELECT CAST(ROUND(QTY*RATE*(100-DISC_PER)/100, 2) AS decimal(18,2)) AS taxbl) t;

/* sales orders behind about one invoice in three */
SELECT SI_ID, ROW_NUMBER() OVER (ORDER BY SI_ID) AS SO_ID
INTO #SOMAP FROM #SI WHERE CANCEL_FLG='N' AND dbo.ZZ_RND(SI_ID,'so')%3 = 0;

SELECT s.SI_ID,
       CAST(CONCAT('SI/', CASE WHEN s.SI_DT < '20260401' THEN '25-26' ELSE '26-27' END, '/',
            RIGHT(CONCAT('0000', ROW_NUMBER() OVER (PARTITION BY CASE WHEN s.SI_DT < '20260401' THEN 1 ELSE 2 END ORDER BY s.SI_ID)), 5)) AS varchar(20)) AS SI_NO,
       s.SI_DT, s.CUST_ID, c.SMAN_ID, c.ST_CD, c.CR_DAYS, c.MOB_NO, s.CANCEL_FLG, m.SO_ID,
       t.taxbl, t.tax, CAST(ROUND(t.taxbl + t.tax, 0) AS decimal(18,2)) AS net
INTO #SH
FROM #SI s
JOIN dbo.TBL_CUST_MST c ON c.CUST_ID = s.CUST_ID
JOIN (SELECT SI_ID, SUM(TAXBL_AMT) AS taxbl, SUM(TAX_AMT) AS tax FROM #SD GROUP BY SI_ID) t ON t.SI_ID = s.SI_ID
LEFT JOIN #SOMAP m ON m.SI_ID = s.SI_ID;

INSERT dbo.TBL_SI_HDR (SI_ID,SI_NO,SI_DT,CUST_ID,SMAN_ID,WH_ID,SO_ID,DUE_DT,TAXBL_AMT,CGST_AMT,SGST_AMT,IGST_AMT,RND_AMT,NET_AMT,CANCEL_FLG,REMARKS)
SELECT SI_ID, SI_NO, SI_DT, CUST_ID, SMAN_ID, dbo.ZZ_RND(SI_ID,'wh')%3+1, SO_ID, DATEADD(day, CR_DAYS, SI_DT), taxbl,
       CASE WHEN ST_CD='32' THEN x.half ELSE 0 END,
       CASE WHEN ST_CD='32' THEN tax - x.half ELSE 0 END,
       CASE WHEN ST_CD='32' THEN 0 ELSE tax END,
       net - taxbl - tax, net, CANCEL_FLG,
       CASE WHEN SI_ID%37=0 THEN CONCAT(N'Call ', MOB_NO, N' before delivery') END
FROM #SH CROSS APPLY (SELECT CAST(ROUND(tax/2, 2) AS decimal(18,2)) AS half) x;

INSERT dbo.TBL_SI_DTL (SI_ID,LN_NO,ITEM_ID,QTY,RATE,DISC_PER,TAXBL_AMT,GST_PER,TAX_AMT,COST_RT)
SELECT SI_ID,LN_NO,ITEM_ID,QTY,RATE,DISC_PER,TAXBL_AMT,GST_PER,TAX_AMT,COST_RT FROM #SD;

INSERT dbo.TBL_SO_HDR (SO_ID,SO_NO,SO_DT,CUST_ID,SMAN_ID,DUE_DT,STATUS_CD)
SELECT h.SO_ID, CONCAT('SO/', RIGHT(CONCAT('0000', h.SO_ID), 5)),
       DATEADD(day, -(dbo.ZZ_RND(h.SI_ID,'sod')%6+1), h.SI_DT), h.CUST_ID, h.SMAN_ID, DATEADD(day, 3, h.SI_DT),
       CASE WHEN dbo.ZZ_RND(h.SI_ID,'sop')%8 = 0 THEN 'P' ELSE 'C' END
FROM #SH h WHERE h.SO_ID IS NOT NULL;

INSERT dbo.TBL_SO_DTL (SO_ID,LN_NO,ITEM_ID,ORD_QTY,INV_QTY,RATE)
SELECT h.SO_ID, d.LN_NO, d.ITEM_ID,
       d.QTY + CASE WHEN d.LN_NO=1 AND dbo.ZZ_RND(h.SI_ID,'sop')%8 = 0 THEN 5 ELSE 0 END, d.QTY, d.RATE
FROM #SH h JOIN #SD d ON d.SI_ID = h.SI_ID WHERE h.SO_ID IS NOT NULL;

/* 150 orders not yet invoiced (every 15th of them cancelled) */
DECLARE @so int = (SELECT MAX(SO_ID) FROM dbo.TBL_SO_HDR);
INSERT dbo.TBL_SO_HDR (SO_ID,SO_NO,SO_DT,CUST_ID,SMAN_ID,DUE_DT,STATUS_CD)
SELECT @so+n.N, CONCAT('SO/', RIGHT(CONCAT('0000', @so+n.N), 5)), d.dt, c.CUST_ID, c.SMAN_ID,
       DATEADD(day, dbo.ZZ_RND(n.N,'podue')%30+3, d.dt), CASE WHEN n.N%15=0 THEN 'X' ELSE 'O' END
FROM #N n
CROSS APPLY (SELECT DATEADD(day, dbo.ZZ_RND(n.N,'pod')%47, CAST('20261015' AS datetime)) AS dt) d
JOIN dbo.TBL_CUST_MST c ON c.CUST_ID = dbo.ZZ_RND(n.N,'poc')%200+1
WHERE n.N <= 150;
INSERT dbo.TBL_SO_DTL (SO_ID,LN_NO,ITEM_ID,ORD_QTY,INV_QTY,RATE)
SELECT @so+n.N, l.N, i.ITEM_ID, dbo.ZZ_RND(n.N*10+l.N,'poq')%50+1, 0, i.SAL_RT
FROM #N n
JOIN #N l ON l.N <= dbo.ZZ_RND(n.N,'pol')%3+1
JOIN dbo.TBL_ITEM_MST i ON i.ITEM_ID = dbo.ZZ_RND(n.N*10+l.N,'poi')%300+1
WHERE n.N <= 150;

/* ---------- sales returns ---------- */
SELECT ROW_NUMBER() OVER (ORDER BY h.SI_ID) AS SR_ID, h.SI_ID, h.CUST_ID, h.ST_CD,
       DATEADD(day, dbo.ZZ_RND(h.SI_ID,'srd')%7+3, h.SI_DT) AS SR_DT,
       d.ITEM_ID, q.qty AS QTY, d.RATE, t.taxbl, CAST(ROUND(t.taxbl*d.GST_PER/100,2) AS decimal(18,2)) AS tax
INTO #SR
FROM #SH h
JOIN #SD d ON d.SI_ID = h.SI_ID AND d.LN_NO = 1
CROSS APPLY (SELECT CAST(FLOOR(d.QTY/2) AS decimal(18,3)) AS qty) q
CROSS APPLY (SELECT CAST(ROUND(q.qty*d.RATE*(100-d.DISC_PER)/100,2) AS decimal(18,2)) AS taxbl) t
WHERE h.CANCEL_FLG='N' AND h.SI_DT <= '20261120' AND d.QTY >= 2 AND dbo.ZZ_RND(h.SI_ID,'sr')%25 = 0;

INSERT dbo.TBL_SR_HDR (SR_ID,SR_NO,SR_DT,SI_ID,CUST_ID,TAXBL_AMT,TAX_AMT,NET_AMT)
SELECT SR_ID, CONCAT('SR/', RIGHT(CONCAT('000', SR_ID), 4)), SR_DT, SI_ID, CUST_ID, taxbl, tax, taxbl+tax FROM #SR;
INSERT dbo.TBL_SR_DTL (SR_ID,LN_NO,ITEM_ID,QTY,RATE,TAXBL_AMT)
SELECT SR_ID, 1, ITEM_ID, QTY, RATE, taxbl FROM #SR;

/* ---------- purchases: one delivery per supplier per month, on the 1st to the 26th, sized from that month's sales ---------- */
SELECT i.SUPP_ID, DATEFROMPARTS(YEAR(h.SI_DT), MONTH(h.SI_DT), 1) AS MDT, d.ITEM_ID,
       CAST(CEILING(SUM(d.QTY) * (95 + dbo.ZZ_RND(d.ITEM_ID*100 + DATEDIFF(month,'20250401',MIN(h.SI_DT)),'pf')%21) / 100) AS decimal(18,3)) AS QTY
INTO #PQ
FROM #SD d
JOIN #SH h ON h.SI_ID = d.SI_ID AND h.CANCEL_FLG='N'
JOIN dbo.TBL_ITEM_MST i ON i.ITEM_ID = d.ITEM_ID
GROUP BY i.SUPP_ID, DATEFROMPARTS(YEAR(h.SI_DT), MONTH(h.SI_DT), 1), d.ITEM_ID;

SELECT DENSE_RANK() OVER (ORDER BY day.PDT, q.SUPP_ID) AS PI_ID,
       ROW_NUMBER() OVER (PARTITION BY q.MDT, q.SUPP_ID ORDER BY q.ITEM_ID) AS LN_NO,
       q.SUPP_ID, day.PDT AS PI_DT, q.ITEM_ID, q.QTY, r.rate AS RATE, i.GST_PER, t.taxbl,
       CAST(ROUND(t.taxbl*i.GST_PER/100,2) AS decimal(18,2)) AS tax
INTO #PD
FROM #PQ q
JOIN dbo.TBL_ITEM_MST i ON i.ITEM_ID = q.ITEM_ID
CROSS APPLY (SELECT CAST(DATEADD(day, dbo.ZZ_RND(q.SUPP_ID*100 + DATEDIFF(month,'20250401',q.MDT),'pidt')%26, q.MDT) AS datetime) AS PDT) day
CROSS APPLY (SELECT CAST(ROUND(i.PUR_RT*(1+DATEDIFF(month,'20250401',q.MDT)*0.004),2) AS decimal(18,2)) AS rate) r
CROSS APPLY (SELECT CAST(ROUND(q.QTY*r.rate,2) AS decimal(18,2)) AS taxbl) t;

SELECT p.PI_ID, p.SUPP_ID, p.PI_DT, s.ST_CD, s.CR_DAYS, SUM(p.taxbl) AS taxbl, SUM(p.tax) AS tax
INTO #PH
FROM #PD p JOIN dbo.TBL_SUPP_MST s ON s.SUPP_ID = p.SUPP_ID
GROUP BY p.PI_ID, p.SUPP_ID, p.PI_DT, s.ST_CD, s.CR_DAYS;

INSERT dbo.TBL_PO_HDR (PO_ID,PO_NO,PO_DT,SUPP_ID,EXP_DT,STATUS_CD)
SELECT PI_ID, CONCAT('PO/', RIGHT(CONCAT('0000', PI_ID), 5)), DATEADD(day, -(dbo.ZZ_RND(PI_ID,'lead')%6+7), PI_DT), SUPP_ID, PI_DT, 'C' FROM #PH;
INSERT dbo.TBL_PO_DTL (PO_ID,LN_NO,ITEM_ID,ORD_QTY,RCVD_QTY,RATE)
SELECT PI_ID, LN_NO, ITEM_ID, QTY + CASE WHEN dbo.ZZ_RND(PI_ID*100+LN_NO,'short')%40=0 AND PI_DT >= '20260901' THEN 10 ELSE 0 END, QTY, RATE FROM #PD;
UPDATE h SET STATUS_CD = 'P' FROM dbo.TBL_PO_HDR h
WHERE EXISTS (SELECT 1 FROM dbo.TBL_PO_DTL d WHERE d.PO_ID = h.PO_ID AND d.RCVD_QTY < d.ORD_QTY);

INSERT dbo.TBL_PI_HDR (PI_ID,PI_NO,PI_DT,SUPP_ID,PO_ID,WH_ID,DUE_DT,TAXBL_AMT,CGST_AMT,SGST_AMT,IGST_AMT,NET_AMT)
SELECT PI_ID, CONCAT('PI/', RIGHT(CONCAT('0000', PI_ID), 5)), PI_DT, SUPP_ID, PI_ID, SUPP_ID%3+1, DATEADD(day, CR_DAYS, PI_DT), taxbl,
       CASE WHEN ST_CD='32' THEN x.half ELSE 0 END,
       CASE WHEN ST_CD='32' THEN tax - x.half ELSE 0 END,
       CASE WHEN ST_CD='32' THEN 0 ELSE tax END,
       taxbl + tax
FROM #PH CROSS APPLY (SELECT CAST(ROUND(tax/2, 2) AS decimal(18,2)) AS half) x;
INSERT dbo.TBL_PI_DTL (PI_ID,LN_NO,ITEM_ID,QTY,RATE,TAXBL_AMT,GST_PER,TAX_AMT)
SELECT PI_ID,LN_NO,ITEM_ID,QTY,RATE,taxbl,GST_PER,tax FROM #PD;

/* 40 purchase orders still open, some overdue */
DECLARE @po int = (SELECT MAX(PO_ID) FROM dbo.TBL_PO_HDR);
INSERT dbo.TBL_PO_HDR (PO_ID,PO_NO,PO_DT,SUPP_ID,EXP_DT,STATUS_CD)
SELECT @po+n.N, CONCAT('PO/', RIGHT(CONCAT('0000', @po+n.N), 5)), d.dt, (n.N*7)%60+1, DATEADD(day, dbo.ZZ_RND(n.N,'exp')%25+5, d.dt), 'O'
FROM #N n CROSS APPLY (SELECT DATEADD(day, dbo.ZZ_RND(n.N,'opo')%45, CAST('20261015' AS datetime)) AS dt) d
WHERE n.N <= 40;
INSERT dbo.TBL_PO_DTL (PO_ID,LN_NO,ITEM_ID,ORD_QTY,RCVD_QTY,RATE)
SELECT @po+n.N, l.N, i.ITEM_ID, dbo.ZZ_RND(n.N*10+l.N,'opq')%100+10, 0, i.PUR_RT
FROM #N n
JOIN #N l ON l.N <= 3
JOIN dbo.TBL_ITEM_MST i ON i.SUPP_ID = (n.N*7)%60+1 AND i.ITEM_ID = (n.N*7)%60+1 + 60*(l.N-1)
WHERE n.N <= 40;

/* ---------- receipts: bills before Aug 2026 mostly settled, newer ones about 72% full and 10% half; grouped per customer per week ---------- */
SELECT h.SI_ID, h.CUST_ID, p.pdt,
       CAST(CASE WHEN k.k < o.full_to THEN b.bal ELSE ROUND(b.bal/2, 0) END AS decimal(18,2)) AS adj
INTO #RA
FROM #SH h
LEFT JOIN #SR r ON r.SI_ID = h.SI_ID
CROSS APPLY (SELECT h.net - ISNULL(r.taxbl + r.tax, 0) AS bal) b
CROSS APPLY (SELECT dbo.ZZ_RND(h.SI_ID,'pk')%100 AS k) k
CROSS APPLY (SELECT CASE WHEN h.SI_DT < '20260801' THEN 94 ELSE 72 END AS full_to, CASE WHEN h.SI_DT < '20260801' THEN 97 ELSE 82 END AS part_to) o
CROSS APPLY (SELECT DATEADD(day, dbo.ZZ_RND(h.SI_ID,'pdays')%90+5, h.SI_DT) AS pdt) p
WHERE h.CANCEL_FLG='N' AND k.k < o.part_to AND p.pdt <= '20261130';

SELECT DENSE_RANK() OVER (ORDER BY DATEDIFF(day,'20250401',pdt)/7, CUST_ID) AS RCPT_ID, SI_ID, CUST_ID, pdt, adj
INTO #RB FROM #RA WHERE adj > 0;

INSERT dbo.TBL_RCPT (RCPT_ID,RCPT_NO,RCPT_DT,CUST_ID,PAY_MODE,AMT)
SELECT RCPT_ID, CONCAT('RC/', RIGHT(CONCAT('0000', RCPT_ID), 5)), MAX(pdt), CUST_ID,
       CASE WHEN SUM(adj) <= 40000 THEN CHOOSE(dbo.ZZ_RND(RCPT_ID,'mode')%4+1,'CASH','CHQ','NEFT','UPI')
            ELSE CHOOSE(dbo.ZZ_RND(RCPT_ID,'mode')%2+1,'CHQ','NEFT') END, SUM(adj)
FROM #RB GROUP BY RCPT_ID, CUST_ID;
INSERT dbo.TBL_RCPT_ADJ (RCPT_ID,SI_ID,ADJ_AMT) SELECT RCPT_ID,SI_ID,adj FROM #RB;

/* 30 advances not yet set against any bill */
DECLARE @rc int = (SELECT MAX(RCPT_ID) FROM dbo.TBL_RCPT);
INSERT dbo.TBL_RCPT (RCPT_ID,RCPT_NO,RCPT_DT,CUST_ID,PAY_MODE,AMT)
SELECT @rc+n.N, CONCAT('RC/', RIGHT(CONCAT('0000', @rc+n.N), 5)), DATEADD(day, dbo.ZZ_RND(n.N,'advd')%600, CAST('20250401' AS datetime)),
       dbo.ZZ_RND(n.N,'advc')%200+1, 'NEFT', (dbo.ZZ_RND(n.N,'adva')%20+1)*5000
FROM #N n WHERE n.N <= 30;

/* ---------- supplier payments ---------- */
SELECT h.PI_ID, h.SUPP_ID, p.pdt, h.taxbl + h.tax AS adj
INTO #PA
FROM #PH h CROSS APPLY (SELECT DATEADD(day, dbo.ZZ_RND(h.PI_ID,'ppd')%46+30, h.PI_DT) AS pdt) p
WHERE dbo.ZZ_RND(h.PI_ID,'ppk')%100 < 85 AND p.pdt <= '20261130';
SELECT DENSE_RANK() OVER (ORDER BY DATEDIFF(day,'20250401',pdt)/7, SUPP_ID) AS PMT_ID, PI_ID, SUPP_ID, pdt, adj INTO #PB FROM #PA;
INSERT dbo.TBL_PMT (PMT_ID,PMT_NO,PMT_DT,SUPP_ID,PAY_MODE,AMT)
SELECT PMT_ID, CONCAT('PM/', RIGHT(CONCAT('0000', PMT_ID), 5)), MAX(pdt), SUPP_ID,
       CHOOSE(dbo.ZZ_RND(PMT_ID,'pmode')%2+1,'CHQ','NEFT'), SUM(adj)
FROM #PB GROUP BY PMT_ID, SUPP_ID;
INSERT dbo.TBL_PMT_ADJ (PMT_ID,PI_ID,ADJ_AMT) SELECT PMT_ID,PI_ID,adj FROM #PB;

/* ---------- stock ledger ---------- */
/* Each item is received into its supplier's godown, which sends the others what they sell each month. */
INSERT dbo.TBL_STK_LEDGER (STK_ID,TRN_DT,TRN_TYP,REF_ID,ITEM_ID,WH_ID,IN_QTY,OUT_QTY,RATE)
SELECT ROW_NUMBER() OVER (ORDER BY x.TRN_DT, x.ord, x.REF_ID, x.ITEM_ID, x.ln), x.TRN_DT, x.TYP, x.REF_ID, x.ITEM_ID, x.WH_ID, x.INQ, x.OUTQ, x.RATE
FROM (
    SELECT CAST('20250401' AS datetime) AS TRN_DT, 0 AS ord, CAST('OB' AS varchar(3)) AS TYP, CAST(NULL AS int) AS REF_ID, i.ITEM_ID, 1 AS ln, i.SUPP_ID%3+1 AS WH_ID,
           CAST(CEILING(ISNULL(s.q,0)/10.0) + 5 AS decimal(18,3)) AS INQ, CAST(0 AS decimal(18,3)) AS OUTQ, i.PUR_RT AS RATE
    FROM dbo.TBL_ITEM_MST i
    LEFT JOIN (SELECT ITEM_ID, SUM(QTY) AS q FROM #PQ GROUP BY ITEM_ID) s ON s.ITEM_ID = i.ITEM_ID
    UNION ALL
    SELECT p.PI_DT, 1, 'PI', p.PI_ID, p.ITEM_ID, p.LN_NO, h.WH_ID, p.QTY, 0, p.RATE
    FROM #PD p JOIN dbo.TBL_PI_HDR h ON h.PI_ID = p.PI_ID
    UNION ALL
    SELECT m.MDT, 2, 'ST', NULL, m.ITEM_ID, v.WH_ID, v.WH_ID, v.INQ, v.OUTQ, i.PUR_RT
    FROM (SELECT DATEADD(month, DATEDIFF(month, 0, h.SI_DT), 0) AS MDT, d.ITEM_ID, h.WH_ID, SUM(d.QTY) AS QTY
          FROM dbo.TBL_SI_DTL d JOIN dbo.TBL_SI_HDR h ON h.SI_ID = d.SI_ID WHERE h.CANCEL_FLG='N'
          GROUP BY DATEADD(month, DATEDIFF(month, 0, h.SI_DT), 0), d.ITEM_ID, h.WH_ID) m
    JOIN dbo.TBL_ITEM_MST i ON i.ITEM_ID = m.ITEM_ID AND m.WH_ID <> i.SUPP_ID%3+1
    CROSS APPLY (VALUES (i.SUPP_ID%3+1, 0, m.QTY), (m.WH_ID, m.QTY, 0)) v(WH_ID, INQ, OUTQ)
    UNION ALL
    SELECT h.SI_DT, 3, 'SI', d.SI_ID, d.ITEM_ID, d.LN_NO, h.WH_ID, 0, d.QTY, d.COST_RT
    FROM dbo.TBL_SI_DTL d JOIN dbo.TBL_SI_HDR h ON h.SI_ID = d.SI_ID WHERE h.CANCEL_FLG='N'
    UNION ALL
    SELECT r.SR_DT, 4, 'SR', r.SR_ID, r.ITEM_ID, 1, h.WH_ID, r.QTY, 0, i.PUR_RT
    FROM #SR r JOIN dbo.TBL_SI_HDR h ON h.SI_ID = r.SI_ID JOIN dbo.TBL_ITEM_MST i ON i.ITEM_ID = r.ITEM_ID
) x;

/* Enough more opening stock to cover what goes out before a month's delivery arrives. */
UPDATE o SET IN_QTY = o.IN_QTY - s.worst
FROM dbo.TBL_STK_LEDGER o
JOIN (SELECT ITEM_ID, MIN(b) AS worst
      FROM (SELECT ITEM_ID, SUM(IN_QTY - OUT_QTY) OVER (PARTITION BY ITEM_ID, WH_ID ORDER BY TRN_DT, STK_ID ROWS UNBOUNDED PRECEDING) AS b
            FROM dbo.TBL_STK_LEDGER) x
      GROUP BY ITEM_ID HAVING MIN(b) < 0) s ON s.ITEM_ID = o.ITEM_ID
WHERE o.TRN_TYP = 'OB';

/* ---------- employees, payroll, users ---------- */
INSERT dbo.TBL_EMP_MST (EMP_ID,EMP_CD,EMP_NM,DEPT_NM,DOB,DOJ,AADHAAR_NO,PAN_NO,MOB_NO,EMAIL_ID,BANK_AC_NO,BASIC_SAL)
SELECT n.N, CONCAT('E', RIGHT(CONCAT('000', n.N), 3)),
       CONCAT(CHOOSE((n.N-1)%9+1,N'Ajith',N'Bindu',N'Cyril',N'Deepa',N'Eldho',N'Farha',N'Gokul',N'Hari',N'Indu'), N' ',
              CHOOSE((n.N-1)/9+1,N'Varghese',N'Sasi',N'Hameed',N'Unni',N'Babu')),
       CHOOSE(n.N%5+1,N'Accounts',N'Sales',N'Stores',N'Admin',N'Delivery'),
       DATEADD(day, dbo.ZZ_RND(n.N,'dob')%9000, CAST('19700101' AS date)),
       DATEADD(day, dbo.ZZ_RND(n.N,'doj')%2500, CAST('20180101' AS date)),
       a.a + dbo.ZZ_VERHOEFF(a.a),
       CONCAT('ZZZPE', RIGHT(CONCAT('000', n.N), 4), 'E'),
       CONCAT('90002', RIGHT(CONCAT('0000', n.N), 5)),
       CONCAT('canary.emp', RIGHT(CONCAT('000', n.N), 4), '@example.com'),
       CONCAT('009998', RIGHT(CONCAT('00000000', n.N), 8)),
       (dbo.ZZ_RND(n.N,'sal')%66 + 15) * 1000
FROM #N n
CROSS APPLY (SELECT CAST(CONCAT('9998', RIGHT(CONCAT('000000', n.N), 7)) AS varchar(11)) AS a) a
WHERE n.N <= 45;

INSERT dbo.TBL_PAY_HDR (PAY_ID,PAY_YM,PROC_DT)
SELECT n.N, CONVERT(char(6), DATEADD(month, n.N-1, CAST('20250401' AS date)), 112), EOMONTH(DATEADD(month, n.N-1, CAST('20250401' AS date)))
FROM #N n WHERE n.N <= 20;
INSERT dbo.TBL_PAY_DTL (PAY_ID,EMP_ID,BASIC_AMT,HRA_AMT,PF_AMT,NET_PAY)
SELECT p.PAY_ID, e.EMP_ID, e.BASIC_SAL, e.BASIC_SAL*0.40, e.BASIC_SAL*0.12, e.BASIC_SAL*1.28
FROM dbo.TBL_PAY_HDR p CROSS JOIN dbo.TBL_EMP_MST e;

INSERT dbo.TBL_USR_MST (USR_ID,LOGIN_NM,PWD_HASH,ROLE_CD)
SELECT n.N, CHOOSE(n.N,'admin','accounts','sales1','stores','auditor'),
       CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT('canary-pwd-', n.N)), 2),
       CHOOSE(n.N,'ADMIN','ACC','SALES','STORE','VIEW')
FROM #N n WHERE n.N <= 5;

/* ---------- general ledger (double entry; every voucher balances) ---------- */
CREATE TABLE #GL (seq int, VCH_TYP varchar(4), VCH_NO varchar(20), VCH_DT datetime, ACC_ID int,
                  PARTY_TYP char(1), PARTY_ID int, DR decimal(18,2), CR decimal(18,2), NARR nvarchar(200));
DECLARE @stk decimal(18,2) = (SELECT CAST(SUM(IN_QTY*RATE) AS decimal(18,2)) FROM dbo.TBL_STK_LEDGER WHERE TRN_TYP='OB');
INSERT #GL VALUES
 (0,'OB','OB/1','20250401',1001,NULL,NULL,200000,0,N'Opening balance'),
 (0,'OB','OB/1','20250401',1002,NULL,NULL,35000000,0,N'Opening balance'),
 (0,'OB','OB/1','20250401',1400,NULL,NULL,@stk,0,N'Opening stock'),
 (0,'OB','OB/1','20250401',3001,NULL,NULL,0,35200000+@stk,N'Opening balance');

INSERT #GL
SELECT 1, 'SI', h.SI_NO, h.SI_DT, v.acc, v.pt, v.pid, v.dr, v.cr, N'Sales invoice'
FROM dbo.TBL_SI_HDR h
JOIN dbo.TBL_CUST_MST c ON c.CUST_ID = h.CUST_ID
CROSS APPLY (VALUES
    (1100,'C',h.CUST_ID,h.NET_AMT,0),
    (CASE WHEN c.ST_CD='96' THEN 4002 ELSE 4001 END,NULL,NULL,0,h.TAXBL_AMT),
    (2101,NULL,NULL,0,h.CGST_AMT),(2102,NULL,NULL,0,h.SGST_AMT),(2103,NULL,NULL,0,h.IGST_AMT),
    (5999,NULL,NULL,CASE WHEN h.RND_AMT<0 THEN -h.RND_AMT ELSE 0 END, CASE WHEN h.RND_AMT>0 THEN h.RND_AMT ELSE 0 END)
) v(acc,pt,pid,dr,cr)
WHERE h.CANCEL_FLG='N' AND (v.dr<>0 OR v.cr<>0);

INSERT #GL
SELECT 2, 'SR', s.SR_NO, s.SR_DT, v.acc, v.pt, v.pid, v.dr, v.cr, N'Sales return'
FROM dbo.TBL_SR_HDR s
JOIN dbo.TBL_CUST_MST c ON c.CUST_ID = s.CUST_ID
CROSS APPLY (SELECT CAST(ROUND(s.TAX_AMT/2,2) AS decimal(18,2)) AS half) x
CROSS APPLY (VALUES
    (4003,NULL,NULL,s.TAXBL_AMT,0),
    (2101,NULL,NULL,CASE WHEN c.ST_CD='32' THEN x.half ELSE 0 END,0),
    (2102,NULL,NULL,CASE WHEN c.ST_CD='32' THEN s.TAX_AMT-x.half ELSE 0 END,0),
    (2103,NULL,NULL,CASE WHEN c.ST_CD='32' THEN 0 ELSE s.TAX_AMT END,0),
    (1100,'C',s.CUST_ID,0,s.NET_AMT)
) v(acc,pt,pid,dr,cr)
WHERE v.dr<>0 OR v.cr<>0;

INSERT #GL
SELECT 3, 'PI', p.PI_NO, p.PI_DT, v.acc, v.pt, v.pid, v.dr, v.cr, N'Purchase invoice'
FROM dbo.TBL_PI_HDR p
CROSS APPLY (VALUES
    (5001,NULL,NULL,p.TAXBL_AMT,0),(1301,NULL,NULL,p.CGST_AMT,0),(1302,NULL,NULL,p.SGST_AMT,0),(1303,NULL,NULL,p.IGST_AMT,0),
    (2001,'S',p.SUPP_ID,0,p.NET_AMT)
) v(acc,pt,pid,dr,cr)
WHERE v.dr<>0 OR v.cr<>0;

INSERT #GL
SELECT 4, 'RCPT', r.RCPT_NO, r.RCPT_DT, v.acc, v.pt, v.pid, v.dr, v.cr, CONCAT(N'Receipt by ', r.PAY_MODE)
FROM dbo.TBL_RCPT r
CROSS APPLY (VALUES (CASE WHEN r.PAY_MODE='CASH' THEN 1001 ELSE 1002 END,NULL,NULL,r.AMT,0),(1100,'C',r.CUST_ID,0,r.AMT)) v(acc,pt,pid,dr,cr);

INSERT #GL
SELECT 5, 'PMT', p.PMT_NO, p.PMT_DT, v.acc, v.pt, v.pid, v.dr, v.cr, CONCAT(N'Payment by ', p.PAY_MODE)
FROM dbo.TBL_PMT p
CROSS APPLY (VALUES (2001,'S',p.SUPP_ID,p.AMT,0),(1002,NULL,NULL,0,p.AMT)) v(acc,pt,pid,dr,cr);

INSERT #GL
SELECT 6, 'JV', CONCAT('SAL/', h.PAY_YM), h.PROC_DT, v.acc, NULL, NULL, v.dr, v.cr, N'Salary for the month'
FROM dbo.TBL_PAY_HDR h
JOIN (SELECT PAY_ID, SUM(BASIC_AMT+HRA_AMT) AS gross, SUM(PF_AMT) AS pf, SUM(NET_PAY) AS net FROM dbo.TBL_PAY_DTL GROUP BY PAY_ID) t ON t.PAY_ID = h.PAY_ID
CROSS APPLY (VALUES (5100,t.gross,0),(2201,0,t.pf),(1002,0,t.net)) v(acc,dr,cr);

INSERT #GL
SELECT 7, 'JV', CONCAT('EXP/', h.PAY_YM), h.PROC_DT, v.acc, NULL, NULL, v.dr, v.cr, N'Rent and electricity'
FROM dbo.TBL_PAY_HDR h
CROSS APPLY (SELECT CAST(18000 + dbo.ZZ_RND(h.PAY_ID,'eb')%9000 AS decimal(18,2)) AS eb) e
CROSS APPLY (VALUES (5101,120000,0),(5102,e.eb,0),(1002,0,120000+e.eb)) v(acc,dr,cr);

INSERT dbo.TBL_GL_TRN (VCH_TYP,VCH_NO,VCH_DT,ACC_ID,PARTY_TYP,PARTY_ID,DR_AMT,CR_AMT,NARR)
SELECT VCH_TYP,VCH_NO,VCH_DT,ACC_ID,PARTY_TYP,PARTY_ID,DR,CR,NARR FROM #GL ORDER BY VCH_DT, seq, VCH_NO, ACC_ID;
GO
DROP FUNCTION dbo.ZZ_RND, dbo.ZZ_VERHOEFF, dbo.ZZ_GSTCHK;
DROP TABLE IF EXISTS #N, #SI, #SL, #SD, #SOMAP, #SH, #SR, #PQ, #PD, #PH, #RA, #RB, #PA, #PB, #GL;
GO
