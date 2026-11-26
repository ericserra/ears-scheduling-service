using EARS.Integration.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EARS.Integration.Infrastructure.Migrations
{
    /// <summary>
    /// Preferências da busca de horários (médica, turno, dias, data inicial e
    /// página). Uma coluna jsonb, como a lista de horários ofertados. Escrita à
    /// mão, sem Designer, como as anteriores; o snapshot foi atualizado junto.
    /// </summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261126120000_PreferenciasDeBuscaNaConversa")]
    public partial class PreferenciasDeBuscaNaConversa : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PreferenciasBuscaJson",
                table: "conversas",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PreferenciasBuscaJson",
                table: "conversas");
        }
    }
}
