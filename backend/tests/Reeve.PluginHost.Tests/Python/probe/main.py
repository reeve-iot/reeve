import asyncio
import platform
import ssl
from http.client import HTTPSConnection

import cryptography
import orjson
import reeve
from cryptography import x509
from cryptography.fernet import Fernet
from reeve.records import Empty, HealthReport

PUBLIC_HOST = "github.com"


def get(context: ssl.SSLContext, port: int) -> bytes:
    connection = HTTPSConnection("localhost", port, context=context, timeout=10)
    try:
        connection.request("GET", "/")
        return connection.getresponse().read()
    finally:
        connection.close()


def check_packages(authority: str) -> None:
    key = Fernet(Fernet.generate_key())
    if orjson.loads(key.decrypt(key.encrypt(orjson.dumps({"on": True})))) != {"on": True}:
        raise reeve.PluginError("orjson and cryptography did not give back what they got.")
    x509.load_pem_x509_certificate(authority.encode())


def check_https(authority: str, port: int) -> None:
    if get(ssl.create_default_context(cadata=authority), port) != b"OK":
        raise reeve.PluginError("The HTTPS server of the test gave another answer.")
    try:
        get(ssl.create_default_context(), port)
    except ssl.SSLCertVerificationError:
        pass
    else:
        raise reeve.PluginError("The certificate of an authority nobody trusts was accepted.")
    connection = HTTPSConnection(PUBLIC_HOST, context=ssl.create_default_context(), timeout=10)
    try:
        connection.connect()
    except ssl.SSLCertVerificationError as error:
        paths = ssl.get_default_verify_paths()
        raise reeve.PluginError(f"The certificate of {PUBLIC_HOST} is not trusted with {paths}: {error}") from error
    finally:
        connection.close()


class Probe(reeve.Plugin):
    async def start(self) -> None:
        authority = self.configuration["authority"]
        await asyncio.to_thread(check_packages, authority)
        await asyncio.to_thread(check_https, authority, self.configuration["port"])

    async def health_get(self, host: reeve.Host, request: Empty) -> HealthReport:
        versions = {
            "Python": platform.python_version(),
            "orjson": orjson.__version__,
            "cryptography": cryptography.__version__,
        }
        described = [f"{name} {version}" for name, version in versions.items()]
        return {"status": "Healthy", "message": ", ".join([*described, ssl.OPENSSL_VERSION])}


if __name__ == "__main__":
    reeve.run(Probe)
