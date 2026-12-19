using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    public partial class NormalizeKtmbTicketIdentifiers : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The migration role owns schema objects. The runtime ticket backfill
            // only repairs data and never creates or replaces this function.
            migrationBuilder.Sql(@"
                CREATE OR REPLACE FUNCTION booking_ticket_identifier(text) RETURNS text
                LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
                  SELECT btrim(coalesce($1, ''), U&'\0009\000a\000b\000c\000d\0020\0085\00a0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200a\2028\2029\202f\205f\3000');
                $$;");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("NormalizeKtmbTicketIdentifiers is forward-only: repair ownership data and roll forward.");
        }
    }
}
