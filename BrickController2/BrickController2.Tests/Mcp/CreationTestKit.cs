// Test helpers of the creation and sequence tool tests: a real CreationManager on a temp SQLite file plus the tool set.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement.Macros;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Sequences;
using BrickController2.McpServer.Creations;
using BrickController2.McpServer.Creations.Tools;
using BrickController2.McpServer.Protocol;
using BrickController2.PlatformServices.InputDevice;
using SQLite;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Repository decorator that can fail on demand: <see cref="FailWhen"/> gets the operation name and a per-operation call
/// count (1-based); returning true makes that call throw before it touches the database.
/// </summary>
public sealed class FaultyRepository(ICreationRepository inner) : ICreationRepository
{
    private readonly Dictionary<string, int> _counts = [];

    /// <summary>
    /// Decides whether a call fails before it touches the database.
    /// </summary>
    public Func<string, int, bool>? FailWhen { get; set; }

    /// <summary>
    /// Decides whether a call fails after it has written to the database (a half done write).
    /// </summary>
    public Func<string, int, bool>? FailAfter { get; set; }

    private async Task Guard(string operation, Func<Task> call)
    {
        _counts[operation] = _counts.GetValueOrDefault(operation) + 1;
        if (FailWhen?.Invoke(operation, _counts[operation]) == true)
        {
            throw new InvalidOperationException($"injected failure in {operation}");
        }

        await call();
        if (FailAfter?.Invoke(operation, _counts[operation]) == true)
        {
            throw new InvalidOperationException($"injected failure after {operation}");
        }
    }

    public Task<List<Creation>> GetCreationsAsync() => inner.GetCreationsAsync();

    public Task<List<Sequence>> GetSequencesAsync() => inner.GetSequencesAsync();

    public Task InsertCreationAsync(Creation creation) => Guard(nameof(InsertCreationAsync), () => inner.InsertCreationAsync(creation));

    public Task UpdateCreationAsync(Creation creation) => Guard(nameof(UpdateCreationAsync), () => inner.UpdateCreationAsync(creation));

    public Task DeleteCreationAsync(Creation creation) => Guard(nameof(DeleteCreationAsync), () => inner.DeleteCreationAsync(creation));

    public Task InsertControllerProfileAsync(Creation creation, ControllerProfile controllerProfile) => inner.InsertControllerProfileAsync(creation, controllerProfile);

    public Task UpdateControllerProfileAsync(ControllerProfile controllerProfile) => inner.UpdateControllerProfileAsync(controllerProfile);

    public Task DeleteControllerProfileAsync(ControllerProfile controllerProfile) => inner.DeleteControllerProfileAsync(controllerProfile);

    public Task InsertControllerEventAsync(ControllerProfile controllerProfile, ControllerEvent controllerEvent) => inner.InsertControllerEventAsync(controllerProfile, controllerEvent);

    public Task UpdateControllerEventAsync(ControllerEvent controllerEvent) => inner.UpdateControllerEventAsync(controllerEvent);

    public Task DeleteControllerEventAsync(ControllerEvent controllerEvent) => inner.DeleteControllerEventAsync(controllerEvent);

    public Task InsertControllerActionAsync(ControllerEvent controllerEvent, ControllerAction controllerAction) => inner.InsertControllerActionAsync(controllerEvent, controllerAction);

    public Task UpdateControllerActionAsync(ControllerAction controllerAction) => Guard(nameof(UpdateControllerActionAsync), () => inner.UpdateControllerActionAsync(controllerAction));

    public Task DeleteControllerActionAsync(ControllerAction controllerAction) => inner.DeleteControllerActionAsync(controllerAction);

    public Task InsertSequenceAsync(Sequence sequence) => Guard(nameof(InsertSequenceAsync), () => inner.InsertSequenceAsync(sequence));

    public Task UpdateSequenceAsync(Sequence sequence) => Guard(nameof(UpdateSequenceAsync), () => inner.UpdateSequenceAsync(sequence));

    public Task DeleteSequenceAsync(Sequence sequence) => Guard(nameof(DeleteSequenceAsync), () => inner.DeleteSequenceAsync(sequence));
}

/// <summary>
/// The creation and sequence tools on a real <see cref="CreationManager"/> with a real <see cref="CreationRepository"/> on a temp
/// SQLite file (the only way to prove foreign keys, text blobs and cascades), wired to the fake control stack of
/// <see cref="ControlHarness"/>.
/// </summary>
public sealed class CreationRig : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"bc2-creations-{Guid.NewGuid():N}.db3");
    private readonly List<SQLiteAsyncConnection> _connections = [];

    public CreationRig(bool control = true)
    {
        H = new ControlHarness(control);
        Repo = new FaultyRepository(new CreationRepository(Connect));
        Manager = new CreationManager(Repo);
        Runner = new SequenceRunner(H.Clock, H.Leases, H.Session, H.Audit);
        Gateway = new CreationGateway(new Lazy<ICreationManager>(() => Manager), H.DeviceManager.Object, H.Session, Runner, H.Clock, H.Audit);
        Validator = new CreationValidator(H.DeviceManager.Object);
        Engine = new ImportEngine(Validator, H.Audit);
        List = new ListCreationsTool(H.Gate, Gateway);
        Export = new ExportCreationsTool(H.Gate, Gateway);
        Import = new ImportCreationsTool(H.Gate, Gateway, Engine);
        Rename = new RenameCreationTool(H.Gate, Gateway);
        Delete = new DeleteCreationTool(H.Gate, Gateway);
        Validate = new ValidateCreationTool(H.Gate, Gateway, Validator);
        Sequences = new ListSequencesTool(H.Gate, Gateway);
        GetSeq = new GetSequenceTool(H.Gate, Gateway);
        ExportSeq = new ExportSequencesTool(H.Gate, Gateway);
        ImportSeq = new ImportSequencesTool(H.Gate, Gateway, Engine);
        CreateSeq = new CreateSequenceTool(H.Gate, Gateway);
        UpdateSeq = new UpdateSequenceTool(H.Gate, Gateway);
        DuplicateSeq = new DuplicateSequenceTool(H.Gate, Gateway);
        DeleteSeq = new DeleteSequenceTool(H.Gate, Gateway);
        StartSeq = new StartSequenceTool(H.Gate, H.DeviceManager.Object, H.Session, Gateway, H.Leases, H.Guard, H.Audit);
        StopSeq = new StopSequenceTool(H.Gate, H.DeviceManager.Object, H.Session, Runner, H.Audit);
    }

    public ControlHarness H { get; }
    public FaultyRepository Repo { get; }
    public CreationManager Manager { get; private set; }
    public CreationGateway Gateway { get; }
    public CreationValidator Validator { get; }
    public ImportEngine Engine { get; }
    public ListCreationsTool List { get; }
    public ExportCreationsTool Export { get; }
    public ImportCreationsTool Import { get; }
    public RenameCreationTool Rename { get; }
    public DeleteCreationTool Delete { get; }
    public ValidateCreationTool Validate { get; }
    public ListSequencesTool Sequences { get; }
    public GetSequenceTool GetSeq { get; }
    public ExportSequencesTool ExportSeq { get; }
    public ImportSequencesTool ImportSeq { get; }
    public CreateSequenceTool CreateSeq { get; }
    public UpdateSequenceTool UpdateSeq { get; }
    public DuplicateSequenceTool DuplicateSeq { get; }
    public DeleteSequenceTool DeleteSeq { get; }
    public StartSequenceTool StartSeq { get; }
    public StopSequenceTool StopSeq { get; }
    public SequenceRunner Runner { get; }

    private SQLiteAsyncConnection Connect(string name)
    {
        var connection = new SQLiteAsyncConnection(_dbPath);
        _connections.Add(connection);
        return connection;
    }

    /// <summary>
    /// A second manager on the same database file, loaded from scratch: what the app would see after a restart.
    /// </summary>
    public async Task<CreationManager> ReloadAsync()
    {
        var manager = new CreationManager(new CreationRepository(Connect));
        await manager.LoadCreationsAndSequencesAsync();
        return manager;
    }

    /// <summary>
    /// Adds a creation through the manager API like the app does: one profile, one event, one action per entry.
    /// </summary>
    public async Task<Creation> AddCreationAsync(string name, string deviceId = "SBrick#AA", int channel = 0, string? sequence = null, int actions = 1)
    {
        var creation = await Manager.AddCreationAsync(name);
        var profile = await Manager.AddControllerProfileAsync(creation, "Profile");
        var controllerEvent = await Manager.AddOrGetControllerEventAsync(profile, "Pad", InputDeviceEventType.Button, "A");
        for (var i = 0; i < actions; i++)
        {
            await Manager.AddOrUpdateControllerActionAsync(
                controllerEvent, deviceId, channel + i, i == 1, sequence is null ? ControllerButtonType.Normal : ControllerButtonType.Sequence, ControllerAxisType.Normal,
                ControllerAxisCharacteristic.Linear, 80, 100, 10, ChannelOutputType.NormalMotor, 90, 0, 0, sequence ?? string.Empty, string.Empty, new MacroChoiceValue(null));
        }

        return creation;
    }

    /// <summary>
    /// Adds a sequence with the given points.
    /// </summary>
    public async Task<Sequence> AddSequenceAsync(string name, bool loop = false, bool interpolate = false, params (float Value, int DurationMs)[] points)
    {
        var sequence = await Manager.AddSequenceAsync(name);
        await Manager.UpdateSequenceAsync(
            sequence, name, loop, interpolate, (points.Length == 0 ? [(0.5f, 500)] : points).Select(p => new SequenceControlPoint { Value = p.Value, DurationMs = p.DurationMs }));
        return sequence;
    }

    /// <summary>
    /// Number of rows of a table (raw SQL), to prove that a delete left no orphans.
    /// </summary>
    public async Task<int> RowsAsync(string table)
    {
        var connection = new SQLiteAsyncConnection(_dbPath);
        try
        {
            return await connection.ExecuteScalarAsync<int>($"select count(*) from {table}");
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    public static string Text(JsonObject result) => result.ToJsonString();

    public void Dispose()
    {
        Runner.Dispose();
        H.Dispose();
        foreach (var connection in _connections)
        {
            connection.CloseAsync().GetAwaiter().GetResult();
        }

        foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_dbPath) + "*"))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // a temp file that stays is harmless
            }
        }
    }
}
