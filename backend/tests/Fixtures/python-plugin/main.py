import reeve
from reeve.records import DiscoveredLightDevice, Empty, HealthReport, InputCommandRequest, LightDevice

SOURCE = "python-lamp"


class Lamp(reeve.Plugin):
    is_on = False

    async def start(self) -> None:
        if fault := self.configuration.get("fault"):
            raise reeve.PluginError(fault, "LAMP_FAULT")
        device: DiscoveredLightDevice = {
            "deviceKind": "light",
            "sourceId": SOURCE,
            "friendlyName": "Python lamp",
            "state": {"stateKey": "on", "displayName": "Power", "isControllable": True},
        }
        await self.host.device_discovered({"device": device})
        await self.report()

    async def health_get(self, host: reeve.Host, request: Empty) -> HealthReport:
        return {"status": "Healthy", "message": "The lamp is ready."}

    async def input_command(self, host: reeve.Host, request: InputCommandRequest) -> None:
        for value in request["command"]["values"]:
            match value:
                case {"key": "light.isOn", "boolValue": bool(is_on)}:
                    self.is_on = is_on
                case _:
                    raise reeve.PluginError(f"{value['key']} cannot be set", "NOT_SUPPORTED")
        await self.report()

    async def report(self) -> None:
        state: LightDevice = {
            "type": "Light",
            "sourceId": SOURCE,
            "friendlyName": "Python lamp",
            "online": True,
            "isOn": self.is_on,
        }
        await self.host.device_state({"sourceId": SOURCE, "state": state})


if __name__ == "__main__":
    reeve.run(Lamp)
