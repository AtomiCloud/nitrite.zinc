using App.StartUp.Options;

namespace App.Modules.Invoices.API.V1;

// The brand details an invoice prints, copied out of the `Brand` settings
// block so the renderer stays a pure function of its arguments (tests build
// one directly; the controller builds one from the live options).
public record InvoiceBrand(
  string Name,
  string Domain,
  string InvoicePrefix,
  string LegalEntityName,
  string RegistrationNumber,
  IReadOnlyList<string> AddressLines
)
{
  public static InvoiceBrand From(BrandOptions o) =>
    new(
      o.Name,
      o.Domain,
      o.InvoicePrefix,
      o.LegalEntity.Name,
      o.LegalEntity.RegistrationNumber,
      o.LegalEntity.AddressLines
    );
}
