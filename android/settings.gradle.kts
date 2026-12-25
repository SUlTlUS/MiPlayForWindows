pluginManagement {
    repositories {
        google()
        mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        exclusiveContent {
            forRepository {
                maven {
                    name = "LiquidGlassDistribution"
                    url = uri(
                        providers.gradleProperty("liquidglassRepo")
                            .getOrElse("C:/IDE/Android/liquidglass_sketch/dist/maven"),
                    )
                }
            }
            filter { includeGroup("dev.liquidglass") }
        }
        google()
        mavenCentral()
    }
}

rootProject.name = "DLNACastAndroid"
include(":app")
