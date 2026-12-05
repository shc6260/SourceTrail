CREATE PROCEDURE dbo.usp_InsertCustomer
    @Name NVARCHAR(50)
AS
BEGIN
    INSERT INTO dbo.Customers(Name) VALUES (@Name);
END
