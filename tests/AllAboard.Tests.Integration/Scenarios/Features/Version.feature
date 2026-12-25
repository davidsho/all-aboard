@Version
Feature: Version

    Someone reporting a problem can say which version they run.

    Scenario: Asking a local build for its version
        When I ask AllAboard for its version
        Then AllAboard answers with version 0.0.0
