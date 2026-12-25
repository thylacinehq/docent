-- Overdue bill list for phone follow-up, bill numbers joined per customer
SELECT c.CUST_NM, c.MOB_NO, COUNT(*) AS BILLS, SUM(o.BAL_AMT) AS OVERDUE_AMT,
       STUFF((SELECT ', ' + x.SI_NO FROM VW_CUST_OS x
              WHERE x.CUST_ID = c.CUST_ID AND x.DUE_DT < '20260901'
              ORDER BY x.SI_DT, x.SI_NO FOR XML PATH('')), 1, 2, '') AS BILL_NOS
FROM VW_CUST_OS o
JOIN TBL_CUST_MST c ON c.CUST_ID = o.CUST_ID
WHERE o.DUE_DT < '20260901'
GROUP BY c.CUST_ID, c.CUST_NM, c.MOB_NO
ORDER BY OVERDUE_AMT DESC, c.CUST_ID;
