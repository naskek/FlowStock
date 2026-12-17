namespace FlowStock.Data;

public sealed partial class PostgresDataStore
{
    public bool HasFillingAdjustmentDocReference(long docId)
    {
        return WithConnection(connection =>
        {
            using var command = CreateCommand(connection, @"
SELECT EXISTS (
    SELECT 1 FROM production_pallet_filling_adjustments
    WHERE source_prd_doc_id = @doc_id
       OR cor_doc_id = @doc_id
       OR replacement_prd_doc_id = @doc_id
);");
            command.Parameters.AddWithValue("@doc_id", docId);
            return (bool)command.ExecuteScalar()!;
        });
    }
}
