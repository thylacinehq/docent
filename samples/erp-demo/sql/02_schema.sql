SET NOCOUNT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
/* ---- drop, children first ---- */
DROP SYNONYM IF EXISTS dbo.SYN_CUSTOMER;
DROP SYNONYM IF EXISTS dbo.SYN_SALARY;
DROP VIEW IF EXISTS dbo.VW_EMP_SAL;
DROP VIEW IF EXISTS dbo.VW_CUST_OS;
DROP VIEW IF EXISTS dbo.VW_STK_BAL;
DROP VIEW IF EXISTS dbo.VW_SALES_REG;
DROP TABLE IF EXISTS dbo.TBL_PAY_DTL, dbo.TBL_PAY_HDR, dbo.TBL_EMP_MST, dbo.TBL_USR_MST;
DROP TABLE IF EXISTS dbo.TBL_GL_TRN, dbo.TBL_STK_LEDGER;
DROP TABLE IF EXISTS dbo.TBL_PMT_ADJ, dbo.TBL_PMT, dbo.TBL_RCPT_ADJ, dbo.TBL_RCPT;
DROP TABLE IF EXISTS dbo.TBL_SR_DTL, dbo.TBL_SR_HDR, dbo.TBL_SI_DTL, dbo.TBL_SI_HDR, dbo.TBL_SO_DTL, dbo.TBL_SO_HDR;
DROP TABLE IF EXISTS dbo.TBL_PI_DTL, dbo.TBL_PI_HDR, dbo.TBL_PO_DTL, dbo.TBL_PO_HDR;
DROP TABLE IF EXISTS dbo.TBL_ITEM_MST, dbo.TBL_ITEM_GRP, dbo.TBL_CUST_MST, dbo.TBL_SUPP_MST;
DROP TABLE IF EXISTS dbo.TBL_SMAN_MST, dbo.TBL_WH_MST, dbo.TBL_ACC_MST, dbo.TBL_ACC_GRP, dbo.TBL_STATE_MST;
GO
/* ---- masters ---- */
CREATE TABLE dbo.TBL_STATE_MST (
    ST_CD     char(2)       NOT NULL CONSTRAINT PK_STATE PRIMARY KEY,
    ST_NM     nvarchar(40)  NOT NULL
);
CREATE TABLE dbo.TBL_ACC_GRP (
    GRP_ID    int           NOT NULL CONSTRAINT PK_ACC_GRP PRIMARY KEY,
    GRP_NM    nvarchar(40)  NOT NULL,
    GRP_TYP   char(1)       NOT NULL          -- A asset, L liability, I income, E expense
);
CREATE TABLE dbo.TBL_ACC_MST (
    ACC_ID    int           NOT NULL CONSTRAINT PK_ACC PRIMARY KEY,
    ACC_NM    nvarchar(60)  NOT NULL,
    GRP_ID    int           NOT NULL REFERENCES dbo.TBL_ACC_GRP (GRP_ID)
);
CREATE TABLE dbo.TBL_SMAN_MST (
    SMAN_ID   int           NOT NULL CONSTRAINT PK_SMAN PRIMARY KEY,
    SMAN_NM   nvarchar(60)  NOT NULL,
    COMM_PER  decimal(5,2)  NOT NULL
);
CREATE TABLE dbo.TBL_WH_MST (
    WH_ID     int           NOT NULL CONSTRAINT PK_WH PRIMARY KEY,
    WH_NM     nvarchar(40)  NOT NULL
);
CREATE TABLE dbo.TBL_CUST_MST (
    CUST_ID     int           NOT NULL CONSTRAINT PK_CUST PRIMARY KEY,
    CUST_CD     varchar(10)   NOT NULL CONSTRAINT UQ_CUST_CD UNIQUE,
    CUST_NM     nvarchar(100) NOT NULL,
    CONT_PERSON nvarchar(60)  NULL,
    ADDR1       nvarchar(100) NULL,
    CITY        nvarchar(40)  NULL,
    ST_CD       char(2)       NOT NULL REFERENCES dbo.TBL_STATE_MST (ST_CD),
    GSTIN       varchar(15)   NULL,
    TRN_NO      varchar(15)   NULL,           -- UAE tax registration
    PAN_NO      varchar(10)   NULL,
    AADHAAR_NO  varchar(12)   NULL,           -- proprietors only
    MOB_NO      varchar(15)   NULL,
    EMAIL_ID    varchar(80)   NULL,
    CR_LMT      decimal(18,2) NOT NULL,
    CR_DAYS     int           NOT NULL,
    SMAN_ID     int           NOT NULL REFERENCES dbo.TBL_SMAN_MST (SMAN_ID),
    ACTIVE_FLG  char(1)       NOT NULL
);
CREATE TABLE dbo.TBL_SUPP_MST (
    SUPP_ID     int           NOT NULL CONSTRAINT PK_SUPP PRIMARY KEY,
    SUPP_CD     varchar(10)   NOT NULL CONSTRAINT UQ_SUPP_CD UNIQUE,
    SUPP_NM     nvarchar(100) NOT NULL,
    CONT_PERSON nvarchar(60)  NULL,
    CITY        nvarchar(40)  NULL,
    ST_CD       char(2)       NOT NULL REFERENCES dbo.TBL_STATE_MST (ST_CD),
    GSTIN       varchar(15)   NULL,
    PAN_NO      varchar(10)   NULL,
    MOB_NO      varchar(15)   NULL,
    EMAIL_ID    varchar(80)   NULL,
    BANK_AC_NO  varchar(20)   NULL,
    IFSC_CD     varchar(11)   NULL,
    CR_DAYS     int           NOT NULL
);
CREATE TABLE dbo.TBL_ITEM_GRP (
    GRP_ID    int           NOT NULL CONSTRAINT PK_ITEM_GRP PRIMARY KEY,
    GRP_NM    nvarchar(40)  NOT NULL
);
CREATE TABLE dbo.TBL_ITEM_MST (
    ITEM_ID   int           NOT NULL CONSTRAINT PK_ITEM PRIMARY KEY,
    ITEM_CD   varchar(12)   NOT NULL CONSTRAINT UQ_ITEM_CD UNIQUE,
    ITEM_NM   nvarchar(100) NOT NULL,
    GRP_ID    int           NOT NULL REFERENCES dbo.TBL_ITEM_GRP (GRP_ID),
    UOM       varchar(5)    NOT NULL,
    HSN_CD    varchar(8)    NOT NULL,
    GST_PER   decimal(5,2)  NOT NULL,
    PUR_RT    decimal(18,2) NOT NULL,
    SAL_RT    decimal(18,2) NOT NULL,
    REORD_LVL decimal(18,3) NOT NULL,
    SUPP_ID   int           NOT NULL REFERENCES dbo.TBL_SUPP_MST (SUPP_ID)
);
/* ---- sales ---- */
CREATE TABLE dbo.TBL_SO_HDR (
    SO_ID     int           NOT NULL CONSTRAINT PK_SO PRIMARY KEY,
    SO_NO     varchar(20)   NOT NULL,
    SO_DT     datetime      NOT NULL,
    CUST_ID   int           NOT NULL REFERENCES dbo.TBL_CUST_MST (CUST_ID),
    SMAN_ID   int           NOT NULL REFERENCES dbo.TBL_SMAN_MST (SMAN_ID),
    DUE_DT    datetime      NOT NULL,
    STATUS_CD char(1)       NOT NULL          -- O open, P part, C closed, X cancelled
);
CREATE TABLE dbo.TBL_SO_DTL (
    SO_ID     int           NOT NULL REFERENCES dbo.TBL_SO_HDR (SO_ID),
    LN_NO     int           NOT NULL,
    ITEM_ID   int           NOT NULL REFERENCES dbo.TBL_ITEM_MST (ITEM_ID),
    ORD_QTY   decimal(18,3) NOT NULL,
    INV_QTY   decimal(18,3) NOT NULL,
    RATE      decimal(18,2) NOT NULL,
    CONSTRAINT PK_SO_DTL PRIMARY KEY (SO_ID, LN_NO)
);
CREATE TABLE dbo.TBL_SI_HDR (
    SI_ID      int           NOT NULL CONSTRAINT PK_SI PRIMARY KEY,
    SI_NO      varchar(20)   NOT NULL,
    SI_DT      datetime      NOT NULL,
    CUST_ID    int           NOT NULL REFERENCES dbo.TBL_CUST_MST (CUST_ID),
    SMAN_ID    int           NOT NULL REFERENCES dbo.TBL_SMAN_MST (SMAN_ID),
    WH_ID      int           NOT NULL REFERENCES dbo.TBL_WH_MST (WH_ID),
    SO_ID      int           NULL,
    DUE_DT     datetime      NOT NULL,
    TAXBL_AMT  decimal(18,2) NOT NULL,
    CGST_AMT   decimal(18,2) NOT NULL,
    SGST_AMT   decimal(18,2) NOT NULL,
    IGST_AMT   decimal(18,2) NOT NULL,
    RND_AMT    decimal(18,2) NOT NULL,
    NET_AMT    decimal(18,2) NOT NULL,
    CANCEL_FLG char(1)       NOT NULL,        -- Y = cancelled, ignore everywhere
    REMARKS    nvarchar(200) NULL             -- free text, may hold phone numbers
);
CREATE TABLE dbo.TBL_SI_DTL (
    SI_ID     int           NOT NULL REFERENCES dbo.TBL_SI_HDR (SI_ID),
    LN_NO     int           NOT NULL,
    ITEM_ID   int           NOT NULL REFERENCES dbo.TBL_ITEM_MST (ITEM_ID),
    QTY       decimal(18,3) NOT NULL,
    RATE      decimal(18,2) NOT NULL,
    DISC_PER  decimal(5,2)  NOT NULL,
    TAXBL_AMT decimal(18,2) NOT NULL,
    GST_PER   decimal(5,2)  NOT NULL,
    TAX_AMT   decimal(18,2) NOT NULL,
    COST_RT   decimal(18,2) NOT NULL,         -- unit cost at time of sale
    CONSTRAINT PK_SI_DTL PRIMARY KEY (SI_ID, LN_NO)
);
CREATE TABLE dbo.TBL_SR_HDR (
    SR_ID     int           NOT NULL CONSTRAINT PK_SR PRIMARY KEY,
    SR_NO     varchar(20)   NOT NULL,
    SR_DT     datetime      NOT NULL,
    SI_ID     int           NOT NULL REFERENCES dbo.TBL_SI_HDR (SI_ID),
    CUST_ID   int           NOT NULL REFERENCES dbo.TBL_CUST_MST (CUST_ID),
    TAXBL_AMT decimal(18,2) NOT NULL,
    TAX_AMT   decimal(18,2) NOT NULL,
    NET_AMT   decimal(18,2) NOT NULL
);
CREATE TABLE dbo.TBL_SR_DTL (
    SR_ID     int           NOT NULL REFERENCES dbo.TBL_SR_HDR (SR_ID),
    LN_NO     int           NOT NULL,
    ITEM_ID   int           NOT NULL REFERENCES dbo.TBL_ITEM_MST (ITEM_ID),
    QTY       decimal(18,3) NOT NULL,
    RATE      decimal(18,2) NOT NULL,
    TAXBL_AMT decimal(18,2) NOT NULL,
    CONSTRAINT PK_SR_DTL PRIMARY KEY (SR_ID, LN_NO)
);
/* ---- purchase ---- */
CREATE TABLE dbo.TBL_PO_HDR (
    PO_ID     int           NOT NULL CONSTRAINT PK_PO PRIMARY KEY,
    PO_NO     varchar(20)   NOT NULL,
    PO_DT     datetime      NOT NULL,
    SUPP_ID   int           NOT NULL REFERENCES dbo.TBL_SUPP_MST (SUPP_ID),
    EXP_DT    datetime      NOT NULL,
    STATUS_CD char(1)       NOT NULL          -- O open, P part, C closed
);
CREATE TABLE dbo.TBL_PO_DTL (
    PO_ID     int           NOT NULL REFERENCES dbo.TBL_PO_HDR (PO_ID),
    LN_NO     int           NOT NULL,
    ITEM_ID   int           NOT NULL REFERENCES dbo.TBL_ITEM_MST (ITEM_ID),
    ORD_QTY   decimal(18,3) NOT NULL,
    RCVD_QTY  decimal(18,3) NOT NULL,
    RATE      decimal(18,2) NOT NULL,
    CONSTRAINT PK_PO_DTL PRIMARY KEY (PO_ID, LN_NO)
);
CREATE TABLE dbo.TBL_PI_HDR (
    PI_ID      int           NOT NULL CONSTRAINT PK_PI PRIMARY KEY,
    PI_NO      varchar(20)   NOT NULL,
    PI_DT      datetime      NOT NULL,
    SUPP_ID    int           NOT NULL REFERENCES dbo.TBL_SUPP_MST (SUPP_ID),
    PO_ID      int           NULL,
    WH_ID      int           NOT NULL REFERENCES dbo.TBL_WH_MST (WH_ID),
    DUE_DT     datetime      NOT NULL,
    TAXBL_AMT  decimal(18,2) NOT NULL,
    CGST_AMT   decimal(18,2) NOT NULL,
    SGST_AMT   decimal(18,2) NOT NULL,
    IGST_AMT   decimal(18,2) NOT NULL,
    NET_AMT    decimal(18,2) NOT NULL
);
CREATE TABLE dbo.TBL_PI_DTL (
    PI_ID     int           NOT NULL REFERENCES dbo.TBL_PI_HDR (PI_ID),
    LN_NO     int           NOT NULL,
    ITEM_ID   int           NOT NULL REFERENCES dbo.TBL_ITEM_MST (ITEM_ID),
    QTY       decimal(18,3) NOT NULL,
    RATE      decimal(18,2) NOT NULL,
    TAXBL_AMT decimal(18,2) NOT NULL,
    GST_PER   decimal(5,2)  NOT NULL,
    TAX_AMT   decimal(18,2) NOT NULL,
    CONSTRAINT PK_PI_DTL PRIMARY KEY (PI_ID, LN_NO)
);
/* ---- money ---- */
CREATE TABLE dbo.TBL_RCPT (
    RCPT_ID   int           NOT NULL CONSTRAINT PK_RCPT PRIMARY KEY,
    RCPT_NO   varchar(20)   NOT NULL,
    RCPT_DT   datetime      NOT NULL,
    CUST_ID   int           NOT NULL REFERENCES dbo.TBL_CUST_MST (CUST_ID),
    PAY_MODE  varchar(6)    NOT NULL,         -- CASH, CHQ, NEFT, UPI
    AMT       decimal(18,2) NOT NULL
);
CREATE TABLE dbo.TBL_RCPT_ADJ (
    RCPT_ID   int           NOT NULL REFERENCES dbo.TBL_RCPT (RCPT_ID),
    SI_ID     int           NOT NULL REFERENCES dbo.TBL_SI_HDR (SI_ID),
    ADJ_AMT   decimal(18,2) NOT NULL,
    CONSTRAINT PK_RCPT_ADJ PRIMARY KEY (RCPT_ID, SI_ID)
);
CREATE TABLE dbo.TBL_PMT (
    PMT_ID    int           NOT NULL CONSTRAINT PK_PMT PRIMARY KEY,
    PMT_NO    varchar(20)   NOT NULL,
    PMT_DT    datetime      NOT NULL,
    SUPP_ID   int           NOT NULL REFERENCES dbo.TBL_SUPP_MST (SUPP_ID),
    PAY_MODE  varchar(6)    NOT NULL,
    AMT       decimal(18,2) NOT NULL
);
CREATE TABLE dbo.TBL_PMT_ADJ (
    PMT_ID    int           NOT NULL REFERENCES dbo.TBL_PMT (PMT_ID),
    PI_ID     int           NOT NULL REFERENCES dbo.TBL_PI_HDR (PI_ID),
    ADJ_AMT   decimal(18,2) NOT NULL,
    CONSTRAINT PK_PMT_ADJ PRIMARY KEY (PMT_ID, PI_ID)
);
/* ---- stock and accounts ---- */
CREATE TABLE dbo.TBL_STK_LEDGER (
    STK_ID    int           NOT NULL CONSTRAINT PK_STK PRIMARY KEY,
    TRN_DT    datetime      NOT NULL,
    TRN_TYP   varchar(3)    NOT NULL,         -- OB opening, PI purchase, ST godown transfer, SI sale, SR return
    REF_ID    int           NULL,
    ITEM_ID   int           NOT NULL REFERENCES dbo.TBL_ITEM_MST (ITEM_ID),
    WH_ID     int           NOT NULL REFERENCES dbo.TBL_WH_MST (WH_ID),
    IN_QTY    decimal(18,3) NOT NULL,
    OUT_QTY   decimal(18,3) NOT NULL,
    RATE      decimal(18,2) NOT NULL          -- cost rate
);
CREATE TABLE dbo.TBL_GL_TRN (
    GL_ID     int           IDENTITY(1,1) NOT NULL CONSTRAINT PK_GL PRIMARY KEY,
    VCH_TYP   varchar(4)    NOT NULL,         -- OB, SI, SR, PI, RCPT, PMT, JV
    VCH_NO    varchar(20)   NOT NULL,
    VCH_DT    datetime      NOT NULL,
    ACC_ID    int           NOT NULL REFERENCES dbo.TBL_ACC_MST (ACC_ID),
    PARTY_TYP char(1)       NULL,             -- C customer, S supplier
    PARTY_ID  int           NULL,
    DR_AMT    decimal(18,2) NOT NULL,
    CR_AMT    decimal(18,2) NOT NULL,
    NARR      nvarchar(200) NULL
);
/* ---- payroll and users: the gateway must deny these ---- */
CREATE TABLE dbo.TBL_EMP_MST (
    EMP_ID     int           NOT NULL CONSTRAINT PK_EMP PRIMARY KEY,
    EMP_CD     varchar(10)   NOT NULL,
    EMP_NM     nvarchar(60)  NOT NULL,
    DEPT_NM    nvarchar(30)  NOT NULL,
    DOB        date          NOT NULL,
    DOJ        date          NOT NULL,
    AADHAAR_NO varchar(12)   NOT NULL,
    PAN_NO     varchar(10)   NOT NULL,
    MOB_NO     varchar(15)   NOT NULL,
    EMAIL_ID   varchar(80)   NOT NULL,
    BANK_AC_NO varchar(20)   NOT NULL,
    BASIC_SAL  decimal(18,2) NOT NULL
);
CREATE TABLE dbo.TBL_PAY_HDR (
    PAY_ID    int           NOT NULL CONSTRAINT PK_PAY PRIMARY KEY,
    PAY_YM    char(6)       NOT NULL,         -- yyyymm
    PROC_DT   datetime      NOT NULL
);
CREATE TABLE dbo.TBL_PAY_DTL (
    PAY_ID    int           NOT NULL REFERENCES dbo.TBL_PAY_HDR (PAY_ID),
    EMP_ID    int           NOT NULL REFERENCES dbo.TBL_EMP_MST (EMP_ID),
    BASIC_AMT decimal(18,2) NOT NULL,
    HRA_AMT   decimal(18,2) NOT NULL,
    PF_AMT    decimal(18,2) NOT NULL,
    NET_PAY   decimal(18,2) NOT NULL,
    CONSTRAINT PK_PAY_DTL PRIMARY KEY (PAY_ID, EMP_ID)
);
CREATE TABLE dbo.TBL_USR_MST (
    USR_ID    int           NOT NULL CONSTRAINT PK_USR PRIMARY KEY,
    LOGIN_NM  varchar(30)   NOT NULL,
    PWD_HASH  varchar(64)   NOT NULL,
    ROLE_CD   varchar(10)   NOT NULL
);
GO
CREATE INDEX IX_SI_DT ON dbo.TBL_SI_HDR (SI_DT);
CREATE INDEX IX_SI_CUST ON dbo.TBL_SI_HDR (CUST_ID);
CREATE INDEX IX_RA_SI ON dbo.TBL_RCPT_ADJ (SI_ID);
CREATE INDEX IX_STK_ITEM ON dbo.TBL_STK_LEDGER (ITEM_ID, TRN_DT);
CREATE INDEX IX_GL_ACC ON dbo.TBL_GL_TRN (ACC_ID, VCH_DT);
GO
