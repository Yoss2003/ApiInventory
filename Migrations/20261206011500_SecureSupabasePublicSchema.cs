using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261206011500_SecureSupabasePublicSchema")]
public partial class SecureSupabasePublicSchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            -- OmniStock only accesses inventory data through its .NET API.
            -- Block Supabase Data API roles from the public schema.
            REVOKE ALL ON SCHEMA public FROM PUBLIC, anon, authenticated, service_role;
            GRANT USAGE, CREATE ON SCHEMA public TO postgres;

            REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA public
                FROM PUBLIC, anon, authenticated, service_role;
            REVOKE ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA public
                FROM PUBLIC, anon, authenticated, service_role;
            REVOKE EXECUTE ON ALL FUNCTIONS IN SCHEMA public
                FROM PUBLIC, anon, authenticated, service_role;

            -- Supabase defaults grant public-schema objects to API roles.
            -- Remove those defaults for objects created by EF Core as postgres.
            ALTER DEFAULT PRIVILEGES FOR ROLE postgres IN SCHEMA public
                REVOKE ALL ON TABLES FROM PUBLIC, anon, authenticated, service_role;
            ALTER DEFAULT PRIVILEGES FOR ROLE postgres IN SCHEMA public
                REVOKE ALL ON SEQUENCES FROM PUBLIC, anon, authenticated, service_role;
            ALTER DEFAULT PRIVILEGES FOR ROLE postgres IN SCHEMA public
                REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC, anon, authenticated, service_role;

            -- Keep RLS enabled as a second protection layer for application tables.
            DO $secure_public_tables$
            DECLARE
                target_table record;
            BEGIN
                FOR target_table IN
                    SELECT tablename
                    FROM pg_tables
                    WHERE schemaname = 'public'
                      AND tableowner = current_user
                LOOP
                    EXECUTE format(
                        'ALTER TABLE public.%I ENABLE ROW LEVEL SECURITY',
                        target_table.tablename
                    );
                END LOOP;
            END;
            $secure_public_tables$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Intentionally do not restore public Data API access when rolling back.
        // Re-exposing inventory tables would be an unsafe implicit side effect.
    }
}
