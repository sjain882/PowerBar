#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace RetroBar.Utilities
{
    [Flags]
    public enum CornerResizeEdge
    {
        None = 0,
        Left = 1,
        Right = 2,
        Top = 4,
        Bottom = 8
    }

    public class CornerButtonLayoutItem : IEquatable<CornerButtonLayoutItem>
    {
        public string Id { get; set; } = string.Empty;
        public int Row { get; set; }
        public int Column { get; set; }
        public int RowSpan { get; set; } = 1;
        public int ColumnSpan { get; set; } = 1;

        public CornerButtonLayoutItem()
        {
        }

        public CornerButtonLayoutItem(string id, int row, int column, int rowSpan = 1, int columnSpan = 1)
        {
            Id = id;
            Row = row;
            Column = column;
            RowSpan = rowSpan;
            ColumnSpan = columnSpan;
        }

        public CornerButtonLayoutItem Clone() => new(Id, Row, Column, RowSpan, ColumnSpan);

        public bool Covers(int row, int col)
            => row >= Row && row < Row + RowSpan && col >= Column && col < Column + ColumnSpan;

        public bool Intersects(int row, int col, int rowSpan, int colSpan)
            => Row < row + rowSpan && Row + RowSpan > row &&
               Column < col + colSpan && Column + ColumnSpan > col;

        public bool Equals(CornerButtonLayoutItem? other)
            => other != null &&
               string.Equals(Id, other.Id, StringComparison.Ordinal) &&
               Row == other.Row &&
               Column == other.Column &&
               RowSpan == other.RowSpan &&
               ColumnSpan == other.ColumnSpan;

        public override bool Equals(object? obj) => obj is CornerButtonLayoutItem other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Id, Row, Column, RowSpan, ColumnSpan);
    }

    /// <summary>
    /// Pure grid layout engine for the corner button cluster (2x2 stacked or 1xN horizontal).
    /// Handles normalization, edge resizing, shelf drop with auto-shrink, removal, and move/swap.
    /// </summary>
    public static class CornerButtonLayoutEngine
    {
        public static List<CornerButtonLayoutItem> BuildDefault(IReadOnlyList<string> defaultOrder, int rows, int cols)
        {
            var result = new List<CornerButtonLayoutItem>(defaultOrder.Count);
            var coords = BuildDefaultCoordinates(rows, cols);

            for (int i = 0; i < defaultOrder.Count && i < coords.Count; i++)
            {
                var (r, c) = coords[i];
                result.Add(new CornerButtonLayoutItem(defaultOrder[i], r, c, 1, 1));
            }

            return result;
        }

        public static List<(int Row, int Col)> BuildDefaultCoordinates(int rows, int cols)
        {
            var coords = new List<(int Row, int Col)>(rows * cols);
            if (rows == 2 && cols == 2)
            {
                // Column-major 2x2: TopLeft, BottomLeft, TopRight, BottomRight
                coords.Add((0, 0));
                coords.Add((1, 0));
                coords.Add((0, 1));
                coords.Add((1, 1));
            }
            else
            {
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        coords.Add((r, c));
                    }
                }
            }

            return coords;
        }

        public static List<CornerButtonLayoutItem> Normalize(
            IReadOnlyList<CornerButtonLayoutItem>? saved,
            IReadOnlyList<string> allowedIds,
            IReadOnlyList<string> fallbackOrder,
            int rows,
            int cols)
        {
            var allowedSet = new HashSet<string>(allowedIds, StringComparer.Ordinal);
            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            var occupied = new bool[rows, cols];
            var result = new List<CornerButtonLayoutItem>();

            if (saved != null && saved.Count > 0)
            {
                foreach (CornerButtonLayoutItem raw in saved)
                {
                    if (raw == null || string.IsNullOrEmpty(raw.Id) || !allowedSet.Contains(raw.Id) || usedIds.Contains(raw.Id))
                    {
                        continue;
                    }

                    int r = Math.Clamp(raw.Row, 0, rows - 1);
                    int c = Math.Clamp(raw.Column, 0, cols - 1);
                    int rs = Math.Clamp(raw.RowSpan, 1, rows - r);
                    int cs = Math.Clamp(raw.ColumnSpan, 1, cols - c);

                    if (!AreaIsFree(occupied, r, c, rs, cs))
                    {
                        continue;
                    }

                    MarkArea(occupied, r, c, rs, cs, true);
                    usedIds.Add(raw.Id);
                    result.Add(new CornerButtonLayoutItem(raw.Id, r, c, rs, cs));
                }
            }

            if (result.Count == 0)
            {
                return BuildDefault(fallbackOrder, rows, cols);
            }

            return result;
        }

        public static CornerResizeEdge GetAllowedResizeEdges(CornerButtonLayoutItem item, int rows, int cols)
        {
            CornerResizeEdge edges = CornerResizeEdge.None;

            if (item.Column > 0 || item.ColumnSpan > 1)
            {
                edges |= CornerResizeEdge.Left;
            }

            if (item.Column + item.ColumnSpan < cols || item.ColumnSpan > 1)
            {
                edges |= CornerResizeEdge.Right;
            }

            if (item.Row > 0 || item.RowSpan > 1)
            {
                edges |= CornerResizeEdge.Top;
            }

            if (item.Row + item.RowSpan < rows || item.RowSpan > 1)
            {
                edges |= CornerResizeEdge.Bottom;
            }

            return edges;
        }

        /// <summary>
        /// Resizes an item on a specific edge by <paramref name="delta"/> cells (+1 = grow outward, -1 = shrink inward).
        /// </summary>
        public static bool TryResize(
            IReadOnlyList<CornerButtonLayoutItem> current,
            string id,
            CornerResizeEdge edge,
            int delta,
            int rows,
            int cols,
            out List<CornerButtonLayoutItem> newLayout,
            out List<string> removedIds)
        {
            newLayout = CloneList(current);
            removedIds = new List<string>();

            if (delta == 0)
            {
                return false;
            }

            int idx = FindIndex(newLayout, id);
            if (idx < 0)
            {
                return false;
            }

            CornerButtonLayoutItem target = newLayout[idx];
            int newRow = target.Row;
            int newCol = target.Column;
            int newRowSpan = target.RowSpan;
            int newColSpan = target.ColumnSpan;

            switch (edge)
            {
                case CornerResizeEdge.Left:
                    if (delta > 0)
                    {
                        if (target.Column <= 0) return false;
                        newCol = target.Column - 1;
                        newColSpan = target.ColumnSpan + 1;
                    }
                    else
                    {
                        if (target.ColumnSpan <= 1) return false;
                        newCol = target.Column + 1;
                        newColSpan = target.ColumnSpan - 1;
                    }
                    break;

                case CornerResizeEdge.Right:
                    if (delta > 0)
                    {
                        if (target.Column + target.ColumnSpan >= cols) return false;
                        newColSpan = target.ColumnSpan + 1;
                    }
                    else
                    {
                        if (target.ColumnSpan <= 1) return false;
                        newColSpan = target.ColumnSpan - 1;
                    }
                    break;

                case CornerResizeEdge.Top:
                    if (delta > 0)
                    {
                        if (target.Row <= 0) return false;
                        newRow = target.Row - 1;
                        newRowSpan = target.RowSpan + 1;
                    }
                    else
                    {
                        if (target.RowSpan <= 1) return false;
                        newRow = target.Row + 1;
                        newRowSpan = target.RowSpan - 1;
                    }
                    break;

                case CornerResizeEdge.Bottom:
                    if (delta > 0)
                    {
                        if (target.Row + target.RowSpan >= rows) return false;
                        newRowSpan = target.RowSpan + 1;
                    }
                    else
                    {
                        if (target.RowSpan <= 1) return false;
                        newRowSpan = target.RowSpan - 1;
                    }
                    break;

                default:
                    return false;
            }

            // Shrinking never collides
            if (delta < 0)
            {
                target.Row = newRow;
                target.Column = newCol;
                target.RowSpan = newRowSpan;
                target.ColumnSpan = newColSpan;
                return true;
            }

            // Growing: resolve any items colliding with the new rect
            target.Row = newRow;
            target.Column = newCol;
            target.RowSpan = newRowSpan;
            target.ColumnSpan = newColSpan;

            var collisions = new List<CornerButtonLayoutItem>();
            for (int i = 0; i < newLayout.Count; i++)
            {
                if (i == idx) continue;
                if (newLayout[i].Intersects(newRow, newCol, newRowSpan, newColSpan))
                {
                    collisions.Add(newLayout[i]);
                }
            }

            // First try shrinking any multi-cell colliding item outside the target rect
            var needsRelocate = new List<CornerButtonLayoutItem>();
            foreach (CornerButtonLayoutItem occ in collisions)
            {
                if (TryShrinkOutsideRect(occ, newRow, newCol, newRowSpan, newColSpan))
                {
                    continue;
                }
                needsRelocate.Add(occ);
            }

            // Next try relocating displaced 1x1 items into free cells; otherwise remove to shelf
            foreach (CornerButtonLayoutItem occ in needsRelocate)
            {
                newLayout.Remove(occ);
            }

            var occupied = BuildOccupancy(newLayout, rows, cols);
            foreach (CornerButtonLayoutItem occ in needsRelocate)
            {
                if (TryFindNearestFreeCell(occupied, occ.Row, occ.Column, rows, cols, out int freeR, out int freeC))
                {
                    occ.Row = freeR;
                    occ.Column = freeC;
                    occ.RowSpan = 1;
                    occ.ColumnSpan = 1;
                    MarkArea(occupied, freeR, freeC, 1, 1, true);
                    newLayout.Add(occ);
                }
                else
                {
                    removedIds.Add(occ.Id);
                }
            }

            return true;
        }

        /// <summary>
        /// Drops a button from the shelf onto (targetRow, targetCol).
        /// Automatically shrinks a spanning occupant (e.g. a 1x2 Start button shrinks to 1x1 next to it),
        /// or shifts a 1x1 occupant into a free/shrunk cell.
        /// </summary>
        public static bool TryDropFromShelf(
            IReadOnlyList<CornerButtonLayoutItem> current,
            string id,
            int targetRow,
            int targetCol,
            int rows,
            int cols,
            out List<CornerButtonLayoutItem> newLayout)
        {
            newLayout = CloneList(current);

            if (targetRow < 0 || targetRow >= rows || targetCol < 0 || targetCol >= cols)
            {
                return false;
            }

            if (FindIndex(newLayout, id) >= 0)
            {
                return false;
            }

            var added = new CornerButtonLayoutItem(id, targetRow, targetCol, 1, 1);
            CornerButtonLayoutItem? occupant = FindCovering(newLayout, targetRow, targetCol);

            if (occupant == null)
            {
                newLayout.Add(added);
                return true;
            }

            // Case 1: Occupant spans multiple cells -> auto-shrink occupant away from the dropped cell
            if (occupant.RowSpan > 1 || occupant.ColumnSpan > 1)
            {
                if (TryShrinkAwayFromCell(occupant, targetRow, targetCol))
                {
                    newLayout.Add(added);
                    return true;
                }
            }

            // Case 2: Occupant is 1x1 -> try moving it to a free cell
            var occupied = BuildOccupancy(newLayout, rows, cols);
            if (TryFindNearestFreeCell(occupied, occupant.Row, occupant.Column, rows, cols, out int freeR, out int freeC))
            {
                occupant.Row = freeR;
                occupant.Column = freeC;
                newLayout.Add(added);
                return true;
            }

            // Case 3: Grid is full, but another item spans >1 cell -> shrink that multi-cell item and move occupant into the freed cell
            for (int i = 0; i < newLayout.Count; i++)
            {
                CornerButtonLayoutItem other = newLayout[i];
                if (ReferenceEquals(other, occupant)) continue;
                if (other.RowSpan > 1 || other.ColumnSpan > 1)
                {
                    if (TryShrinkByOneCell(other, out int freedR, out int freedC))
                    {
                        occupant.Row = freedR;
                        occupant.Column = freedC;
                        newLayout.Add(added);
                        return true;
                    }
                }
            }

            // Case 4: Every cell is already occupied by a 1x1 button -> replace occupant (puts occupant on shelf)
            newLayout.Remove(occupant);
            newLayout.Add(added);
            return true;
        }

        public static bool TryRemoveToShelf(
            IReadOnlyList<CornerButtonLayoutItem> current,
            string id,
            out List<CornerButtonLayoutItem> newLayout)
        {
            newLayout = CloneList(current);
            if (newLayout.Count <= 1)
            {
                return false;
            }

            int idx = FindIndex(newLayout, id);
            if (idx < 0)
            {
                return false;
            }

            newLayout.RemoveAt(idx);
            return true;
        }

        /// <summary>
        /// Moves or swaps an already-placed button toward the cell (targetRow, targetCol).
        /// </summary>
        public static bool TryMoveOrSwap(
            IReadOnlyList<CornerButtonLayoutItem> current,
            string id,
            int targetRow,
            int targetCol,
            int rows,
            int cols,
            out List<CornerButtonLayoutItem> newLayout)
        {
            newLayout = CloneList(current);
            if (targetRow < 0 || targetRow >= rows || targetCol < 0 || targetCol >= cols)
            {
                return false;
            }

            int idx = FindIndex(newLayout, id);
            if (idx < 0)
            {
                return false;
            }

            CornerButtonLayoutItem moving = newLayout[idx];
            if (moving.Covers(targetRow, targetCol))
            {
                return false;
            }

            // 1. 1x1 tile moved to empty cell or swapped with neighbor
            if (moving.RowSpan == 1 && moving.ColumnSpan == 1)
            {
                CornerButtonLayoutItem? occupant = FindCovering(newLayout, targetRow, targetCol);
                if (occupant == null)
                {
                    moving.Row = targetRow;
                    moving.Column = targetCol;
                    return true;
                }

                if (occupant.RowSpan == 1 && occupant.ColumnSpan == 1)
                {
                    int oldR = moving.Row;
                    int oldC = moving.Column;
                    moving.Row = occupant.Row;
                    moving.Column = occupant.Column;
                    occupant.Row = oldR;
                    occupant.Column = oldC;
                    return true;
                }

                // 1x1 dragged onto a wide horizontal tile (e.g. 1x2 in a 2x2 grid) -> swap rows cleanly
                if (rows == 2 && occupant.RowSpan == 1 && occupant.ColumnSpan == cols && occupant.Row != moving.Row)
                {
                    int srcRow = moving.Row;
                    int dstRow = occupant.Row;
                    // Verify no vertical-spanning item blocks swapping the two rows
                    if (!newLayout.Any(x => x.RowSpan > 1))
                    {
                        foreach (var item in newLayout)
                        {
                            if (item.Row == srcRow) item.Row = dstRow;
                            else if (item.Row == dstRow) item.Row = srcRow;
                        }
                        return true;
                    }
                }

                // 1x1 dragged onto a tall vertical tile (e.g. 2x1 in a 2x2 grid) -> swap columns cleanly
                if (cols == 2 && occupant.ColumnSpan == 1 && occupant.RowSpan == rows && occupant.Column != moving.Column)
                {
                    int srcCol = moving.Column;
                    int dstCol = occupant.Column;
                    if (!newLayout.Any(x => x.ColumnSpan > 1))
                    {
                        foreach (var item in newLayout)
                        {
                            if (item.Column == srcCol) item.Column = dstCol;
                            else if (item.Column == dstCol) item.Column = srcCol;
                        }
                        return true;
                    }
                }

                // Single-row mode: 1x1 swapped with adjacent wider horizontal tile
                if (rows == 1 && occupant.ColumnSpan > 1)
                {
                    int oldCol = moving.Column;
                    if (oldCol == occupant.Column - 1)
                    {
                        int shiftEnd = occupant.Column + occupant.ColumnSpan - 1;
                        occupant.Column -= 1;
                        moving.Column = shiftEnd;
                        if (!HasAnyOverlap(newLayout, rows, cols))
                        {
                            return true;
                        }
                    }
                    else if (oldCol == occupant.Column + occupant.ColumnSpan)
                    {
                        int occStart = occupant.Column;
                        occupant.Column += 1;
                        moving.Column = occStart;
                        if (!HasAnyOverlap(newLayout, rows, cols))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }

            // 2. Full-width horizontal tile (e.g. 1x2 in 2x2) moved vertically to another row -> swap rows
            if (moving.RowSpan == 1 && moving.ColumnSpan == cols && targetRow != moving.Row)
            {
                if (!newLayout.Any(x => x.RowSpan > 1))
                {
                    int srcRow = moving.Row;
                    int dstRow = targetRow;
                    foreach (var item in newLayout)
                    {
                        if (item.Row == srcRow) item.Row = dstRow;
                        else if (item.Row == dstRow) item.Row = srcRow;
                    }
                    return true;
                }
            }

            // 3. Full-height vertical tile (e.g. 2x1 in 2x2) moved horizontally to another col -> swap columns
            if (moving.ColumnSpan == 1 && moving.RowSpan == rows && targetCol != moving.Column)
            {
                if (!newLayout.Any(x => x.ColumnSpan > 1))
                {
                    int srcCol = moving.Column;
                    int dstCol = targetCol;
                    foreach (var item in newLayout)
                    {
                        if (item.Column == srcCol) item.Column = dstCol;
                        else if (item.Column == dstCol) item.Column = srcCol;
                    }
                    return true;
                }
            }

            // 4. Multi-column tile in single-row mode shifted left or right by 1 step
            if (rows == 1 && moving.RowSpan == 1)
            {
                int step = targetCol < moving.Column ? -1 : 1;
                int newCol = moving.Column + step;
                if (newCol < 0 || newCol + moving.ColumnSpan > cols)
                {
                    return false;
                }

                int enteringCol = step < 0 ? newCol : moving.Column + moving.ColumnSpan;
                int vacatedCol = step < 0 ? moving.Column + moving.ColumnSpan - 1 : moving.Column;
                CornerButtonLayoutItem? blocker = FindCovering(newLayout, 0, enteringCol);

                if (blocker == null)
                {
                    moving.Column = newCol;
                    return true;
                }

                if (blocker.ColumnSpan == 1)
                {
                    moving.Column = newCol;
                    blocker.Column = vacatedCol;
                    return true;
                }

                // Swap two adjacent multi-col tiles if possible
                if (step > 0 && blocker.Column == enteringCol)
                {
                    int origStart = moving.Column;
                    blocker.Column = origStart;
                    moving.Column = origStart + blocker.ColumnSpan;
                    return !HasAnyOverlap(newLayout, rows, cols);
                }
                if (step < 0 && blocker.Column + blocker.ColumnSpan == moving.Column)
                {
                    int blockerStart = blocker.Column;
                    moving.Column = blockerStart;
                    blocker.Column = blockerStart + moving.ColumnSpan;
                    return !HasAnyOverlap(newLayout, rows, cols);
                }
            }

            return false;
        }

        private static bool TryShrinkAwayFromCell(CornerButtonLayoutItem item, int avoidRow, int avoidCol)
        {
            if (!item.Covers(avoidRow, avoidCol))
            {
                return true;
            }

            // Prefer shrinking along the single spanned axis when 1xN or Nx1
            if (item.ColumnSpan > 1 && item.RowSpan == 1)
            {
                if (avoidCol == item.Column)
                {
                    item.Column += 1;
                    item.ColumnSpan -= 1;
                    return true;
                }
                if (avoidCol == item.Column + item.ColumnSpan - 1)
                {
                    item.ColumnSpan -= 1;
                    return true;
                }
                // Middle cell of a 1x3 or 1x4: keep the larger side
                int leftCount = avoidCol - item.Column;
                int rightCount = (item.Column + item.ColumnSpan - 1) - avoidCol;
                if (leftCount >= rightCount)
                {
                    item.ColumnSpan = leftCount;
                }
                else
                {
                    item.Column = avoidCol + 1;
                    item.ColumnSpan = rightCount;
                }
                return true;
            }

            if (item.RowSpan > 1 && item.ColumnSpan == 1)
            {
                if (avoidRow == item.Row)
                {
                    item.Row += 1;
                    item.RowSpan -= 1;
                    return true;
                }
                if (avoidRow == item.Row + item.RowSpan - 1)
                {
                    item.RowSpan -= 1;
                    return true;
                }
            }

            // 2x2 full block: shrink vertically away from avoidRow so it stays a clean 1x2 bar on the opposite row
            if (item.RowSpan > 1 && item.ColumnSpan > 1)
            {
                if (avoidRow == item.Row)
                {
                    item.Row += 1;
                    item.RowSpan -= 1;
                    return true;
                }
                if (avoidRow == item.Row + item.RowSpan - 1)
                {
                    item.RowSpan -= 1;
                    return true;
                }
            }

            return false;
        }

        private static bool TryShrinkOutsideRect(CornerButtonLayoutItem item, int rectRow, int rectCol, int rectRowSpan, int rectColSpan)
        {
            if (item.RowSpan == 1 && item.ColumnSpan == 1)
            {
                return false;
            }

            int origRow = item.Row;
            int origCol = item.Column;
            int origRowSpan = item.RowSpan;
            int origColSpan = item.ColumnSpan;

            // Try keeping the non-overlapping horizontal portion
            if (origColSpan > 1)
            {
                // Non-overlapping left portion
                if (origCol < rectCol)
                {
                    int newSpan = rectCol - origCol;
                    if (newSpan >= 1)
                    {
                        item.Row = origRow;
                        item.Column = origCol;
                        item.RowSpan = origRowSpan;
                        item.ColumnSpan = newSpan;
                        if (!item.Intersects(rectRow, rectCol, rectRowSpan, rectColSpan))
                        {
                            return true;
                        }
                    }
                }

                // Non-overlapping right portion
                int rectRight = rectCol + rectColSpan;
                int itemRight = origCol + origColSpan;
                if (itemRight > rectRight)
                {
                    int newSpan = itemRight - rectRight;
                    if (newSpan >= 1)
                    {
                        item.Row = origRow;
                        item.Column = rectRight;
                        item.RowSpan = origRowSpan;
                        item.ColumnSpan = newSpan;
                        if (!item.Intersects(rectRow, rectCol, rectRowSpan, rectColSpan))
                        {
                            return true;
                        }
                    }
                }
            }

            // Try keeping the non-overlapping vertical portion
            if (origRowSpan > 1)
            {
                if (origRow < rectRow)
                {
                    int newSpan = rectRow - origRow;
                    if (newSpan >= 1)
                    {
                        item.Row = origRow;
                        item.Column = origCol;
                        item.RowSpan = newSpan;
                        item.ColumnSpan = origColSpan;
                        if (!item.Intersects(rectRow, rectCol, rectRowSpan, rectColSpan))
                        {
                            return true;
                        }
                    }
                }

                int rectBottom = rectRow + rectRowSpan;
                int itemBottom = origRow + origRowSpan;
                if (itemBottom > rectBottom)
                {
                    int newSpan = itemBottom - rectBottom;
                    if (newSpan >= 1)
                    {
                        item.Row = rectBottom;
                        item.Column = origCol;
                        item.RowSpan = newSpan;
                        item.ColumnSpan = origColSpan;
                        if (!item.Intersects(rectRow, rectCol, rectRowSpan, rectColSpan))
                        {
                            return true;
                        }
                    }
                }
            }

            item.Row = origRow;
            item.Column = origCol;
            item.RowSpan = origRowSpan;
            item.ColumnSpan = origColSpan;
            return false;
        }

        private static bool TryShrinkByOneCell(CornerButtonLayoutItem item, out int freedRow, out int freedCol)
        {
            if (item.ColumnSpan > 1 && item.RowSpan == 1)
            {
                freedRow = item.Row;
                freedCol = item.Column + item.ColumnSpan - 1;
                item.ColumnSpan -= 1;
                return true;
            }

            if (item.RowSpan > 1 && item.ColumnSpan == 1)
            {
                freedRow = item.Row + item.RowSpan - 1;
                freedCol = item.Column;
                item.RowSpan -= 1;
                return true;
            }

            if (item.RowSpan > 1 && item.ColumnSpan > 1)
            {
                freedRow = item.Row;
                freedCol = item.Column;
                item.Row += 1;
                item.RowSpan -= 1;
                return true;
            }

            freedRow = 0;
            freedCol = 0;
            return false;
        }

        private static bool TryFindNearestFreeCell(bool[,] occupied, int fromRow, int fromCol, int rows, int cols, out int bestRow, out int bestCol)
        {
            bestRow = -1;
            bestCol = -1;
            int bestDist = int.MaxValue;

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (occupied[r, c]) continue;
                    int dist = Math.Abs(r - fromRow) + Math.Abs(c - fromCol);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestRow = r;
                        bestCol = c;
                    }
                }
            }

            return bestRow >= 0;
        }

        private static bool[,] BuildOccupancy(IReadOnlyList<CornerButtonLayoutItem> items, int rows, int cols)
        {
            var occupied = new bool[rows, cols];
            for (int i = 0; i < items.Count; i++)
            {
                MarkArea(occupied, items[i].Row, items[i].Column, items[i].RowSpan, items[i].ColumnSpan, true);
            }
            return occupied;
        }

        private static bool AreaIsFree(bool[,] occupied, int row, int col, int rowSpan, int colSpan)
        {
            for (int r = row; r < row + rowSpan; r++)
            {
                for (int c = col; c < col + colSpan; c++)
                {
                    if (occupied[r, c]) return false;
                }
            }
            return true;
        }

        private static void MarkArea(bool[,] occupied, int row, int col, int rowSpan, int colSpan, bool value)
        {
            for (int r = row; r < row + rowSpan; r++)
            {
                for (int c = col; c < col + colSpan; c++)
                {
                    occupied[r, c] = value;
                }
            }
        }

        private static bool HasAnyOverlap(IReadOnlyList<CornerButtonLayoutItem> items, int rows, int cols)
        {
            var occupied = new bool[rows, cols];
            foreach (var item in items)
            {
                if (item.Row < 0 || item.Column < 0 || item.Row + item.RowSpan > rows || item.Column + item.ColumnSpan > cols)
                {
                    return true;
                }

                if (!AreaIsFree(occupied, item.Row, item.Column, item.RowSpan, item.ColumnSpan))
                {
                    return true;
                }

                MarkArea(occupied, item.Row, item.Column, item.RowSpan, item.ColumnSpan, true);
            }
            return false;
        }

        private static CornerButtonLayoutItem? FindCovering(IReadOnlyList<CornerButtonLayoutItem> items, int row, int col)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Covers(row, col))
                {
                    return items[i];
                }
            }
            return null;
        }

        private static int FindIndex(IReadOnlyList<CornerButtonLayoutItem> items, string id)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (string.Equals(items[i].Id, id, StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return -1;
        }

        private static List<CornerButtonLayoutItem> CloneList(IReadOnlyList<CornerButtonLayoutItem> items)
        {
            var copy = new List<CornerButtonLayoutItem>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                copy.Add(items[i].Clone());
            }
            return copy;
        }
    }
}
