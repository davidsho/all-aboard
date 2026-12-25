@Version
Feature: Version

    Someone reporting a problem can say which version they run.

    Scenario: Asking a local build for its version
        When I ask ProjectName for its version
        Then ProjectName answers with version 0.0.0
