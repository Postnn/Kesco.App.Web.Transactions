using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components.Grid;

namespace Kesco.App.Web.Transactions.Services;

/// <summary>Читает отображаемые значения операций для печати и Excel.</summary>
public sealed class TransactionCellReader : IClayGridCellReader
{
    private readonly bool _print;

    /// <summary>Создаёт читатель числового Excel либо печати с единицей валюты в строке.</summary>
    public TransactionCellReader(bool print = false) => _print = print;

    /// <inheritdoc />
    public bool TryGetCellValue(IDetailRow row, ClayColumnMeta column, out object? value, out Type valueType)
    {
        if (row.Item is not TransactionSearchRow item)
        {
            value = null;
            valueType = typeof(string);
            return false;
        }
        value = column.ColumnId switch
        {
            0 => item.Id,
            1 => item.Date,
            2 => item.PersonBeforeName,
            3 => item.PersonAfterName,
            4 => item.ProjectBeforeName,
            5 => item.ProjectAfterName,
            6 => _print && item.Amount.HasValue ? $"{item.Amount:N2}{item.Unit}" : item.Amount,
            100 => item.CurrencyId.HasValue ? $"{item.CurrencyId}:{item.Unit}" : item.Unit,
            7 => string.Join(" | ", new[] { item.BasisDocumentText, item.ProofDocumentText,
                item.ContractDocumentText, item.AnnexDocumentText }.Where(x => !string.IsNullOrWhiteSpace(x))),
            8 => item.AmountRub,
            9 => item.Description,
            10 => $"Кп.{item.ProjectBeforeName} / Дп.{item.ProjectAfterName}",
            11 => item.ProofDocumentNumber,
            12 => item.StoreBeforeName,
            13 => item.StoreAfterName,
            _ => null
        };
        valueType = column.ColumnId switch
        {
            0 => typeof(int),
            1 => typeof(DateTime?),
            6 => _print ? typeof(string) : typeof(decimal?),
            8 => typeof(decimal?),
            _ => typeof(string)
        };
        return column.ColumnId is >= 0 and <= 13 || column.ColumnId == 100;
    }
}
