/* Integrity checks: the load fails if the books or the stock do not add up. */
SET NOCOUNT ON;
GO
IF EXISTS (SELECT 1 FROM dbo.TBL_GL_TRN GROUP BY VCH_TYP, VCH_NO HAVING SUM(DR_AMT) <> SUM(CR_AMT))
    THROW 50001, 'unbalanced voucher', 1;
IF EXISTS (SELECT 1 FROM (SELECT SUM(IN_QTY - OUT_QTY) OVER (PARTITION BY ITEM_ID ORDER BY TRN_DT, STK_ID ROWS UNBOUNDED PRECEDING) AS b FROM dbo.TBL_STK_LEDGER) x WHERE b < 0)
    THROW 50002, 'negative stock', 1;
IF EXISTS (SELECT 1 FROM dbo.TBL_SI_HDR WHERE NET_AMT <> TAXBL_AMT + CGST_AMT + SGST_AMT + IGST_AMT + RND_AMT)
    THROW 50003, 'invoice header does not add up', 1;
IF (SELECT SUM(DR_AMT - CR_AMT) FROM dbo.TBL_GL_TRN WHERE ACC_ID = 1100)
   <> (SELECT SUM(BAL_AMT) FROM dbo.VW_CUST_OS)
    - (SELECT SUM(AMT) FROM dbo.TBL_RCPT r WHERE NOT EXISTS (SELECT 1 FROM dbo.TBL_RCPT_ADJ a WHERE a.RCPT_ID = r.RCPT_ID))
    THROW 50004, 'debtors control does not match bills less advances', 1;
GO
SELECT t.name AS TABLE_NAME, SUM(p.rows) AS ROW_CNT
FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0,1)
GROUP BY t.name ORDER BY t.name;
SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS GL_CHECKSUM, SUM(DR_AMT) AS GL_DR, SUM(CR_AMT) AS GL_CR FROM dbo.TBL_GL_TRN;
GO
