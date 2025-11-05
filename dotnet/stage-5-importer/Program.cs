using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Stage5Importer;

/* Prompt used
write me a console app that ingest this 2 CSV into sqlite database called data.db in the same directory. 
make sure this console app doesnt disrupt the azure functions. 
create the table if not presence.
*/

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            var dataDirectory = ResolveDataDirectory(args.FirstOrDefault());
            if (!Directory.Exists(dataDirectory))
            {
                Console.Error.WriteLine($"Data directory not found: {dataDirectory}");
                return 1;
            }

            var passengerCsv = Path.Combine(dataDirectory, "stage-5-passenger.csv");
            var vitalCsv = Path.Combine(dataDirectory, "stage-5-vital.csv");
            if (!File.Exists(passengerCsv) || !File.Exists(vitalCsv))
            {
                Console.Error.WriteLine("Required CSV files are missing in the data directory.");
                return 1;
            }

            var databasePath = Path.Combine(dataDirectory, "data.db");
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();

            using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            await EnsureSchemaAsync(connection);

            await using var rawTransaction = await connection.BeginTransactionAsync();
            var transaction = (SqliteTransaction)rawTransaction;
            await IngestPassengersAsync(connection, transaction, passengerCsv);
            await IngestVitalsAsync(connection, transaction, vitalCsv);
            await transaction.CommitAsync();

            Console.WriteLine($"Ingestion completed successfully. Database located at: {databasePath}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Ingestion failed: {ex.Message}");
            return 1;
        }
    }

    private static string ResolveDataDirectory(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        var probe = AppContext.BaseDirectory;
        for (var i = 0; i < 5; i++)
        {
            var candidate = Path.Combine(probe, "stage-5-data");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            probe = Path.GetFullPath(Path.Combine(probe, ".."));
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "stage-5-data");
    }

    private static async Task EnsureSchemaAsync(SqliteConnection connection)
    {
        const string passengersTable = @"
            CREATE TABLE IF NOT EXISTS passengers (
                passenger_id INTEGER PRIMARY KEY,
                passenger_name TEXT NOT NULL
            );";

        const string vitalsTable = @"
            CREATE TABLE IF NOT EXISTS vital_signs (
                vital_id INTEGER PRIMARY KEY,
                passenger_id INTEGER NOT NULL,
                recorded_at TEXT NOT NULL,
                heart_rate_bpm INTEGER,
                systolic_bp_mmHg INTEGER,
                diastolic_bp_mmHg INTEGER,
                spo2_pct INTEGER,
                body_temp_c REAL,
                respiration_rate_bpm INTEGER,
                FOREIGN KEY(passenger_id) REFERENCES passengers(passenger_id)
            );";

        await connection.ExecuteNonQueryAsync(passengersTable);
        await connection.ExecuteNonQueryAsync(vitalsTable);
    }

    private static async Task IngestPassengersAsync(SqliteConnection connection, SqliteTransaction transaction, string csvPath)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            INSERT INTO passengers (passenger_id, passenger_name)
            VALUES ($id, $name)
            ON CONFLICT(passenger_id) DO UPDATE SET passenger_name = excluded.passenger_name;";

        var idParam = command.CreateParameter();
        idParam.ParameterName = "$id";
        command.Parameters.Add(idParam);

        var nameParam = command.CreateParameter();
        nameParam.ParameterName = "$name";
        command.Parameters.Add(nameParam);

        await foreach (var row in ReadCsvAsync(csvPath))
        {
            if (row.Length < 2 || !int.TryParse(row[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var passengerId))
            {
                continue;
            }

            idParam.Value = passengerId;
            nameParam.Value = row[1];
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task IngestVitalsAsync(SqliteConnection connection, SqliteTransaction transaction, string csvPath)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            INSERT INTO vital_signs (
                vital_id,
                passenger_id,
                recorded_at,
                heart_rate_bpm,
                systolic_bp_mmHg,
                diastolic_bp_mmHg,
                spo2_pct,
                body_temp_c,
                respiration_rate_bpm)
            VALUES (
                $vitalId,
                $passengerId,
                $recordedAt,
                $heartRate,
                $systolic,
                $diastolic,
                $spo2,
                $bodyTemp,
                $respRate)
            ON CONFLICT(vital_id) DO UPDATE SET
                passenger_id = excluded.passenger_id,
                recorded_at = excluded.recorded_at,
                heart_rate_bpm = excluded.heart_rate_bpm,
                systolic_bp_mmHg = excluded.systolic_bp_mmHg,
                diastolic_bp_mmHg = excluded.diastolic_bp_mmHg,
                spo2_pct = excluded.spo2_pct,
                body_temp_c = excluded.body_temp_c,
                respiration_rate_bpm = excluded.respiration_rate_bpm;";

        var parameters = new[]
        {
            command.CreateParameter(),
            command.CreateParameter(),
            command.CreateParameter(),
            command.CreateParameter(),
            command.CreateParameter(),
            command.CreateParameter(),
            command.CreateParameter(),
            command.CreateParameter(),
            command.CreateParameter()
        };

        var names = new[]
        {
            "$vitalId", "$passengerId", "$recordedAt", "$heartRate", "$systolic", "$diastolic", "$spo2", "$bodyTemp", "$respRate"
        };

        for (var i = 0; i < parameters.Length; i++)
        {
            parameters[i].ParameterName = names[i];
            command.Parameters.Add(parameters[i]);
        }

        await foreach (var row in ReadCsvAsync(csvPath))
        {
            if (row.Length < 9)
            {
                continue;
            }

            if (!int.TryParse(row[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var vitalId) ||
                !int.TryParse(row[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var passengerId))
            {
                continue;
            }

            parameters[0].Value = vitalId;
            parameters[1].Value = passengerId;
            parameters[2].Value = row[2];
            parameters[3].Value = ParseNullableInt(row[3]);
            parameters[4].Value = ParseNullableInt(row[4]);
            parameters[5].Value = ParseNullableInt(row[5]);
            parameters[6].Value = ParseNullableInt(row[6]);
            parameters[7].Value = ParseNullableDouble(row[7]);
            parameters[8].Value = ParseNullableInt(row[8]);

            await command.ExecuteNonQueryAsync();
        }
    }

    private static async IAsyncEnumerable<string[]> ReadCsvAsync(string path)
    {
        var lineIndex = 0;
        await foreach (var line in File.ReadLinesAsync(path))
        {
            lineIndex++;
            if (lineIndex == 1)
            {
                continue; // skip header
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var columns = SplitCsvLine(line);
            if (columns.Length == 0)
            {
                continue;
            }

            yield return columns;
        }
    }

    private static string[] SplitCsvLine(string line)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];

            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }

                continue;
            }

            if (ch == ',' && !inQuotes)
            {
                values.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        values.Add(current.ToString().Trim());
        return values.Select(v => v.Trim().Trim('"')).ToArray();
    }

    private static object? ParseNullableInt(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
        {
            return result;
        }

        return DBNull.Value;
    }

    private static object? ParseNullableDouble(string value)
    {
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
        {
            return result;
        }

        return DBNull.Value;
    }

    private static Task ExecuteNonQueryAsync(this SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteNonQueryAsync();
    }
}
