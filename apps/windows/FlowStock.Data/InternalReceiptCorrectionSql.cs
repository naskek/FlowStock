namespace FlowStock.Data;

// A corrected source PRD remains CLOSED, but its exact source component
// no longer covers INTERNAL production demand. Do not match by HU or stock balance.
internal static class InternalReceiptCorrectionSql
{
    // Callers use d = the PRD and dl = its current positive document line.
    internal const string ExcludeCorrectedSource = @"
      AND NOT EXISTS (
          SELECT 1
          FROM production_pallets corrected
          INNER JOIN production_pallet_lines corrected_line
              ON corrected_line.production_pallet_id = corrected.id
          LEFT JOIN order_lines corrected_order_line
              ON corrected_order_line.id = corrected_line.order_line_id
          INNER JOIN orders source_order
              ON source_order.id = COALESCE(corrected.order_id, d.order_id, corrected_order_line.order_id)
          WHERE corrected.prd_doc_id = d.id
            AND corrected.status = 'CORRECTED'
            AND corrected_line.doc_line_id = dl.id
            AND source_order.order_type = 'INTERNAL'
      )";
}
