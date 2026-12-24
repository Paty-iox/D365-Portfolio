-- Creates the tables of invoices and payments that the flow Copilot-GetPaymentStatus reads. Run it once, after create-vendor-table.sql
CREATE TABLE dbo.ERP_Invoices (
    invoice_id INT NOT NULL CONSTRAINT PK_ERP_Invoices PRIMARY KEY,
    vendor_number NVARCHAR(20) NOT NULL CONSTRAINT FK_ERP_Invoices_vendor_number REFERENCES dbo.ERP_VendorMaster (vendor_number),
    invoice_number NVARCHAR(50) NOT NULL,
    invoice_date DATETIME2 NOT NULL,
    invoice_amount DECIMAL(18, 2) NOT NULL,
    paid_amount DECIMAL(18, 2) NULL,
    invoice_status NVARCHAR(20) NOT NULL
);

CREATE TABLE dbo.ERP_Payments (
    payment_id INT NOT NULL CONSTRAINT PK_ERP_Payments PRIMARY KEY,
    vendor_number NVARCHAR(20) NOT NULL CONSTRAINT FK_ERP_Payments_vendor_number REFERENCES dbo.ERP_VendorMaster (vendor_number),
    payment_date DATETIME2 NOT NULL,
    payment_amount DECIMAL(18, 2) NOT NULL,
    payment_method NVARCHAR(50) NULL
);
