-- Creates the table of vendors that the service reads. Run it once in a new database
CREATE TABLE dbo.ERP_VendorMaster (
    vendor_id INT NOT NULL CONSTRAINT PK_ERP_VendorMaster PRIMARY KEY,
    vendor_number NVARCHAR(20) NOT NULL CONSTRAINT UQ_ERP_VendorMaster_vendor_number UNIQUE,
    company_name NVARCHAR(200) NOT NULL,
    payment_terms NVARCHAR(20) NOT NULL,
    credit_limit DECIMAL(18, 2) NULL,
    ytd_purchases DECIMAL(18, 2) NULL,
    open_po_count INT NULL,
    open_po_value DECIMAL(18, 2) NULL,
    last_payment_date DATETIME2 NULL,
    last_payment_amount DECIMAL(18, 2) NULL,
    average_days_to_pay INT NULL,
    vendor_since DATETIME2 NULL,
    vendor_status NVARCHAR(20) NULL,
    currency_code NVARCHAR(3) NOT NULL,
    tax_id NVARCHAR(20) NULL,
    duns_number NVARCHAR(15) NULL,
    primary_contact NVARCHAR(100) NULL,
    contact_email NVARCHAR(100) NULL,
    contact_phone NVARCHAR(20) NULL
);
