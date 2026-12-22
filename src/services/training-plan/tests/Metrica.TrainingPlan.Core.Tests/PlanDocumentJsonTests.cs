using static Metrica.TrainingPlan.Core.Tests.PlanSamples;

namespace Metrica.TrainingPlan.Core.Tests;

public sealed class PlanDocumentJsonTests
{
    private static PlanDocument Rich() => PlanDocument.Create(
        WorkoutSport.Multisport,
        [
            new Mesocycle(PhaseKind.Base, "Base \"estate\"", [Week(300, false, new PlannedDayWorkout(0, "tpl-a", WorkoutSport.Run), new PlannedDayWorkout(3, "tpl-b")), new Microcycle(null, 7.5, true, [])], StartWeek: 1),
            new Mesocycle(PhaseKind.Taper, null, [Week(150)], 3, 7, 55.5),
            Meso(PhaseKind.Race, 1),
        ],
        new PlanGoal("Triathlon sprint", new DateOnly(2027, 7, 4), "triathlon"),
        new DateOnly(2027, 5, 17));

    [Fact]
    public void RoundTrip_IsLosslessAndByteStable()
    {
        foreach (var plan in new[] { Rich(), SixteenWeekPlan(), PlanDocument.Create(WorkoutSport.Swim, []) })
        {
            var json = PlanDocumentJson.Serialize(plan);

            var back = PlanDocumentJson.Deserialize(json);

            Assert.Equal(json, PlanDocumentJson.Serialize(back));
            Assert.Equal(json, PlanDocumentJson.Serialize(plan));
            Assert.Equal(plan.SchemaVersion, back.SchemaVersion);
            Assert.Equal(plan.Goal, back.Goal);
            Assert.Equal(plan.StartDate, back.StartDate);
            Assert.Equal(plan.Mesocycles.Count, back.Mesocycles.Count);
        }
    }

    [Fact]
    public void Serialize_UsesCamelCase_ContractNames_AndFixedOrder()
    {
        var plan = PlanDocument.Create(
            WorkoutSport.Ride,
            [new Mesocycle(PhaseKind.Peak, null, [new Microcycle(250, null, false, [new PlannedDayWorkout(2, "t1", WorkoutSport.Ride)])])],
            new PlanGoal("Gara", new DateOnly(2027, 9, 5), null),
            new DateOnly(2027, 8, 30));

        Assert.Equal(
            "{\"schemaVersion\":1,\"sport\":\"ride\",\"goal\":{\"name\":\"Gara\",\"date\":\"2027-09-05\"},\"startDate\":\"2027-08-30\"," +
            "\"mesocycles\":[{\"phase\":\"peak\",\"microcycles\":[{\"targetTss\":250,\"isRecovery\":false,\"workouts\":[{\"dayIndex\":2,\"templateId\":\"t1\",\"sport\":\"ride\"}]}]}]}",
            PlanDocumentJson.Serialize(plan));
    }

    [Fact]
    public void AllPhases_HaveTheirContractNames()
    {
        var names = new Dictionary<PhaseKind, string>
        {
            [PhaseKind.Base] = "base", [PhaseKind.Build] = "build", [PhaseKind.Peak] = "peak",
            [PhaseKind.Taper] = "taper", [PhaseKind.Race] = "race", [PhaseKind.Recovery] = "recovery",
        };
        foreach (var (phase, name) in names)
        {
            var json = PlanDocumentJson.Serialize(Plan(Meso(phase, 1)));
            Assert.Contains($"\"phase\":\"{name}\"", json);
            Assert.Equal(phase, PlanDocumentJson.Deserialize(json).Mesocycles[0].Phase);
        }
    }

    [Fact]
    public void Deserialize_MissingFields_StayNull_AndTheValidatorReportsThem()
    {
        var plan = PlanDocumentJson.Deserialize("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":[{\"phase\":\"base\"}]}");

        var errors = PlanValidator.Validate(plan);

        Assert.True(Has(errors, "mesocycles[0].microcycles", ValidationErrorTypes.Required));

        var noMesos = PlanDocumentJson.Deserialize("{\"schemaVersion\":1,\"sport\":\"run\"}");
        Assert.True(Has(PlanValidator.Validate(noMesos), "mesocycles", ValidationErrorTypes.Required));

        var micro = PlanDocumentJson.Deserialize("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":[{\"phase\":\"base\",\"microcycles\":[{\"workouts\":[{\"dayIndex\":1}]}]}]}");
        errors = PlanValidator.Validate(micro);
        Assert.True(Has(errors, "mesocycles[0].microcycles[0]", ValidationErrorTypes.Required));
        Assert.True(Has(errors, "mesocycles[0].microcycles[0].workouts[0].templateId", ValidationErrorTypes.Required));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"sport\":\"run\"}")]
    [InlineData("{\"schemaVersion\":1}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"bike\",\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"extra\":1,\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":\"1\",\"sport\":\"run\",\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":1.5,\"sport\":\"run\",\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":99999999999,\"sport\":\"run\",\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":{}}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":[1]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":[{\"phase\":\"warmup\"}]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":[{}]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":[{\"phase\":\"base\",\"microcycles\":[{\"isRecovery\":\"yes\"}]}]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":[{\"phase\":\"base\",\"microcycles\":[{\"targetTss\":\"9\"}]}]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":[{\"phase\":\"base\",\"microcycles\":[{\"workouts\":[{\"templateId\":\"a\"}]}]}]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":[{\"phase\":\"base\",\"microcycles\":[{\"workouts\":[{\"dayIndex\":1,\"sport\":\"x\"}]}]}]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"startDate\":\"2027-13-01\",\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"startDate\":\"01/02/2027\",\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"startDate\":20270101,\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"goal\":{\"date\":\"2027-02-30\"},\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"goal\":{\"venue\":\"x\"},\"mesocycles\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"goal\":\"x\",\"mesocycles\":[]}")]
    public void Deserialize_MalformedInput_ThrowsPlanFormatException(string json)
    {
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Deserialize(json));
    }

    [Fact]
    public void Deserialize_Null_Throws_AndTooDeepJsonThrows()
    {
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Deserialize(null!));
        var deep = string.Concat(Enumerable.Repeat("[", 200)) + string.Concat(Enumerable.Repeat("]", 200));
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Deserialize(deep));
    }

    [Fact]
    public void Serialize_UnrepresentableValues_ThrowPlanFormatException()
    {
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Serialize(Plan(new Mesocycle(PhaseKind.Base, null, [Week(double.NaN)]))));
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Serialize(Plan(new Mesocycle(PhaseKind.Base, null, [Week(double.PositiveInfinity)]))));
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Serialize(Plan(new Mesocycle((PhaseKind)42, null, [Week(1)]))));
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Serialize(SixteenWeekPlan(sport: (WorkoutSport)9)));
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Serialize(new PlanDocument(1, WorkoutSport.Run, null, null, null!)));
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Serialize(Plan(new Mesocycle(PhaseKind.Base, null, null!))));
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Serialize(Plan(new Mesocycle(PhaseKind.Base, null, [null!]))));
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Serialize(Plan(new Mesocycle(PhaseKind.Base, null, [new Microcycle(1, null, false, null!)]))));
        Assert.Throws<PlanFormatException>(() => PlanDocumentJson.Serialize(Plan(null!)));
        Assert.Throws<ArgumentNullException>(() => PlanDocumentJson.Serialize(null!));
    }

    [Fact]
    public void Deserialized_AcceptsNullValuesAsAbsent()
    {
        var plan = PlanDocumentJson.Deserialize("{\"schemaVersion\":1,\"sport\":\"run\",\"goal\":null,\"startDate\":null,\"mesocycles\":[{\"phase\":\"base\",\"name\":null,\"microcycles\":[{\"targetTss\":null,\"targetHours\":3,\"workouts\":null}]}]}");

        Assert.Null(plan.Goal);
        Assert.Null(plan.StartDate);
        Assert.Empty(plan.Mesocycles[0].Microcycles[0].Workouts);
        Assert.False(plan.Mesocycles[0].Microcycles[0].IsRecovery);
    }
}
