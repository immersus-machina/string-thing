namespace StringThing.FSharp

open System
open System.Collections.Concurrent
open System.Data.Common

module internal OrdinalCache =

    type private CachedOrdinals =
        { MappedColumns: string list
          ResultColumnNames: string[]
          Ordinals: int[] }

    let private cache = ConcurrentDictionary<string * int * Type, CachedOrdinals>()

    let private resultColumnsMatch (reader: DbDataReader) (resultColumnNames: string[]) : bool =
        let rec namesMatchFrom columnIndex =
            columnIndex >= resultColumnNames.Length
            || (String.Equals(reader.GetName columnIndex, resultColumnNames.[columnIndex], StringComparison.Ordinal)
                && namesMatchFrom (columnIndex + 1))
        reader.FieldCount = resultColumnNames.Length && namesMatchFrom 0

    let resolve (reader: DbDataReader) (filePath: string, lineNumber: int) (rowType: Type) (columns: string list) : int[] =
        if List.isEmpty columns then
            Array.empty
        else
            let key = (filePath, lineNumber, rowType)
            match cache.TryGetValue key with
            | true, cached when cached.MappedColumns = columns && resultColumnsMatch reader cached.ResultColumnNames ->
                cached.Ordinals
            | _ ->
                let ordinals = columns |> List.map reader.GetOrdinal |> List.toArray
                let resultColumnNames = Array.init reader.FieldCount reader.GetName
                cache.[key] <- { MappedColumns = columns; ResultColumnNames = resultColumnNames; Ordinals = ordinals }
                ordinals
