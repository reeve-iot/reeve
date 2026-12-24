# Cameras

See your cameras in Reeve, and let an automation react when somebody stands at the door. You need cameras that offer an
RTSP stream.

Reeve shows live pictures. It does not record and it does not recognise people by itself. If you want that, run
[Frigate](https://frigate.video) next to it. Reeve can use what Frigate sees.

At the bottom of the menu, switch from **Basic** to **Advanced** first.

## 1. Start the media plane

The media plane is a helper container that fetches the picture from the camera once and passes it on to everybody who
watches. RTSP cameras stay dark without it. You start it once for all cameras.

1. Open **Integrations > Media plane**. The **Overview** tab says that it is not deployed.
2. Set **Network external service** to `host`. This opens port 8189 on your machine, which phones and browsers use for
   the picture.
3. As **LAN host** enter the address of the machine that runs Reeve, for example `192.168.1.20`.
4. Choose **Review deployment**, read what the container may do, and choose **Deploy the media plane**.

If the machine has a firewall, allow port 8189 for UDP and TCP. The number has to stay 8189.

On Kubernetes, choose `loadBalancer` instead of `host` and enter the address that the load balancer gets.

## 2. Add a camera

1. Find the stream address of your camera. It looks like `rtsp://192.168.1.40:554/stream1`. The manual or a search for
   the model and "RTSP" helps. In the camera's own app you may have to switch RTSP on.
2. Test it with VLC (**Media > Open Network Stream**). If VLC shows nothing, Reeve will not either.
3. In Reeve, [install the plugin](plugins.md#install-a-plugin) **RTSP Camera** and add an instance. One instance is one
   camera.
4. Enter a **Camera name** and the **RTSP stream URL**. The user name and password go into their own fields, not into
   the address.
5. If the camera can turn, enter its **ONVIF address** too. Leave it empty otherwise.

The camera then appears as a device. Put it [in a room](devices-and-rooms.md#put-a-device-in-a-room-and-name-it) and tap
**Show live**.

> **Note:** A camera from this plugin always says Online, because Reeve contacts it only when somebody watches. If you
> want to know that a camera has failed, watch it with another tool.

## 3. React to what a camera sees

If you run Frigate, Reeve can use what it recognises: people, cars, number plates, sounds and motion.

1. Add the camera to Reeve as above.
2. Install the plugin **Frigate detections** and add an instance for each camera.
3. As **Camera in Reeve** enter the id of the camera. Open the camera in Reeve and copy the last part of the address in
   the browser.
4. Enter the address of the MQTT broker that Frigate uses, and the name of the camera in Frigate's configuration.
5. Switch on **Also report sounds** or **Report motion** if you want them.

An [automation](automations.md) can then start with a trigger such as **Camera — object detected**. For example: Frigate
sees a person at the front door after dark, and the light comes on.

Reeve gets the message, not the recording. You still watch recordings in Frigate.

## If the picture stays dark

| What you see | What to check |
|---|---|
| The tile is dark, the plugin is healthy | Does the stream address work in VLC? Is the media plane running? |
| The picture works at home, not on the road | Reach Reeve through a [VPN](remote-access.md#away-from-home). That is the simplest way |
| It works, but with a long delay | The browser cannot use port 8189. Check the firewall and **LAN host** |
| No controls to turn the camera | The camera does not offer them in the way Reeve needs. The picture still works |

## Next

- [The phone app](phone-app.md), also as a baby monitor
- [People and access](people-and-access.md): who may see which camera
- [The media plane in detail](../operations/media-plane.md), in the technical docs
