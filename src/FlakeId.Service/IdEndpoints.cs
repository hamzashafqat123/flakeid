using System.Globalization;
using System.Text.Json.Serialization;
using FlakeId.Core;
using FlakeId.Leasing;

namespace FlakeId.Service;

/// <param name="Id">The ID as a decimal string. JavaScript cannot hold it as a number.</param>
/// <param name="Text">The same ID as 11 characters of base 62.</param>
/// <param name="Time">When it was made, by the clock of the node that made it.</param>
public sealed record IdDetails(
    [property: JsonConverter(typeof(FlakeJsonConverter))] long Id, string Text, DateTimeOffset Time, int Node, int Sequence);

public sealed record IdBatch(int Count, IReadOnlyList<string> Ids);

public sealed record LayoutInfo(int TimeBits, int NodeBits, int SequenceBits, DateTimeOffset Epoch, DateTimeOffset LastTime);

public sealed record NodeStatus(bool Issuing, int? Node, long? Fence, DateTimeOffset? LeasedUntil, LayoutInfo Layout);

public static class IdEndpoints
{
    public const int MaxBatch = 1000;

    public static void MapIds(this WebApplication app)
    {
        app.MapPost("/ids", (FlakeNode node) => TypedResults.Ok(Describe(node.Layout, node.Next())))
            .WithTags("IDs").WithSummary("Make one ID")
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/ids/batch", IResult (FlakeNode node, int count) =>
            {
                if (count is < 1 or > MaxBatch)
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["count"] = [$"count must be between 1 and {MaxBatch}."],
                    });
                }

                var ids = new long[count];
                node.Fill(ids);
                return TypedResults.Ok(new IdBatch(count, Array.ConvertAll(ids, id => id.ToString(CultureInfo.InvariantCulture))));
            })
            .WithTags("IDs").WithSummary($"Make up to {MaxBatch} IDs, in ascending order")
            .Produces<IdBatch>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/ids/{id}", IResult (FlakeNode node, string id) => FlakeJsonConverter.TryParse(id, out var value)
                ? TypedResults.Ok(Describe(node.Layout, value))
                : Invalid("An ID is a decimal number from 0 to 9223372036854775807."))
            .WithTags("IDs").WithSummary("Take an ID apart")
            .Produces<IdDetails>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapGet("/ids/text/{text}", IResult (FlakeNode node, string text) => Base62.TryDecode(text, out var value)
                ? TypedResults.Ok(Describe(node.Layout, value))
                : Invalid("The text form has exactly 11 characters from 0-9, A-Z and a-z, up to AzL8n0Y58m7."))
            .WithTags("IDs").WithSummary("Take the text form of an ID apart")
            .Produces<IdDetails>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapGet("/status", (FlakeNode node) => TypedResults.Ok(StatusOf(node)))
            .WithTags("Node").WithSummary("Node number, lease and layout");

        app.MapGet("/health", (FlakeNode node) => CanIssue(node)
                ? Results.Ok(new { status = "ok" })
                : Results.Problem("This node cannot issue IDs right now.", statusCode: StatusCodes.Status503ServiceUnavailable))
            .WithTags("Node").WithSummary("200 if this server can issue an ID, 503 if not");
    }

    private static IdDetails Describe(FlakeLayout layout, long id)
    {
        var parts = layout.Decode(id);
        return new IdDetails(id, Base62.Encode(id), parts.Time, parts.Node, parts.Sequence);
    }

    private static NodeStatus StatusOf(FlakeNode node)
    {
        var (lease, layout) = (node.Lease, node.Layout);
        return new NodeStatus(
            CanIssue(node),
            lease?.Node,
            lease?.Fence,
            lease is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(lease.UntilMs),
            new LayoutInfo(
                layout.TimeBits,
                layout.NodeBits,
                layout.SequenceBits,
                DateTimeOffset.FromUnixTimeMilliseconds(layout.EpochMs),
                layout.LastTime));
    }

    // Uses up one ID. That is the only check that covers the lease and the clock.
    private static bool CanIssue(FlakeNode node) => node.TryFill(stackalloc long[1], out _) == 1;

    private static IResult Invalid(string detail) =>
        TypedResults.Problem(detail, statusCode: StatusCodes.Status400BadRequest, title: "Not an ID");
}
