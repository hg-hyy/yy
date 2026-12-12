using Microsoft.Agents.AI;
using Newtonsoft.Json;
using System.ComponentModel;

namespace Agent.Skills;

public class WeatherAnalysisSkill : AgentClassSkill<WeatherAnalysisSkill>
{
    public override AgentSkillFrontmatter Frontmatter { get; } = new(
        name: "weather-analysis",
        description: "Analyze weather data and provide advice. " +
                     "Use when the user wants weather-based recommendations.");

    protected override string Instructions => """
        Use this skill when the user asks for weather advice or analysis.

        1. Review the weather-guide resource for interpretation rules.
        2. Use the analyze script to evaluate the conditions.
        3. Present a clear recommendation based on the result.
        """;

    [AgentSkillResource("weather-guide")]
    [Description("Guide for interpreting weather conditions and making recommendations.")]
    public string WeatherGuide => """
        # Weather Interpretation Guide

        | Condition   | Temperature | Advice                        |
        |-------------|-------------|-------------------------------|
        | Sunny       | > 30°C      | Stay hydrated, use sunscreen  |
        | Sunny       | 20-30°C     | Great day for outdoor activity|
        | Cloudy      | any         | Carry a light jacket          |
        | Rainy        | any         | Bring umbrella, avoid floods  |
        | Stormy      | any         | Stay indoors if possible      |
        """;

    [AgentSkillScript("analyze")]
    [Description("Evaluates weather condition and temperature, returns advice as JSON.")]
    private static string Analyze(string condition, double temperatureCelsius)
    {
        string advice = (condition.ToLower(), temperatureCelsius) switch
        {
            ("sunny", > 30) => "Stay hydrated and use sunscreen.",
            ("sunny", > 20) => "Great day for outdoor activities.",
            ("cloudy", _) => "Carry a light jacket.",
            ("rainy", _) => "Bring an umbrella.",
            ("stormy", _) => "Stay indoors if possible.",
            _ => "Check local forecasts for details.",
        };
        return JsonConvert.SerializeObject(new { condition, temperatureCelsius, advice });
    }
}

