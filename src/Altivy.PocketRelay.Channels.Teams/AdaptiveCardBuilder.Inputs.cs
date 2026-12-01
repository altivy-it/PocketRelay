using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Domain.Interactions;

namespace Altivy.PocketRelay.Channels.Teams;

internal sealed partial class AdaptiveCardBuilder
{
    private static JsonObject BuildInput(InteractionQuestion question)
    {
        var label = question.Title ?? question.Message;
        var input = question.Kind switch
        {
            QuestionKind.Numeric or QuestionKind.WholeNumber => NumberInput(question),
            QuestionKind.Toggle => new JsonObject
            {
                ["type"] = "Input.Toggle",
                ["title"] = question.Message,
                ["valueOn"] = "true",
                ["valueOff"] = "false",
                ["value"] = "false",
            },
            QuestionKind.SingleChoice or QuestionKind.MultiChoice => ChoiceInput(question),
            _ => new JsonObject { ["type"] = "Input.Text", ["maxLength"] = 1000 },
        };

        input["id"] = question.Id;
        input["label"] = label;
        input["isRequired"] = question.Required;
        if (question.Required)
            input["errorMessage"] = "Resposta obrigatoria.";

        return input;
    }

    private static JsonObject NumberInput(InteractionQuestion question)
    {
        var input = new JsonObject { ["type"] = "Input.Number" };
        if (question.Min is { } min)
            input["min"] = min;

        if (question.Max is { } max)
            input["max"] = max;

        return input;
    }

    private static JsonObject ChoiceInput(InteractionQuestion question)
    {
        var choices = new JsonArray();
        foreach (var option in question.Options)
        {
            choices.Append(new JsonObject
            {
                ["title"] = option.Label,
                ["value"] = option.Id,
            });
        }

        return new JsonObject
        {
            ["type"] = "Input.ChoiceSet",
            ["style"] = "expanded",
            ["isMultiSelect"] = question.Kind == QuestionKind.MultiChoice,
            ["choices"] = choices,
        };
    }
}
