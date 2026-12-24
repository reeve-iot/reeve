# Cameras

See your cameras in Reeve next to the lights and the locks, and let an automation react when somebody stands at the door.
Your cameras need to offer an RTSP stream.

Reeve gives you the live picture, and you choose the recorder. It works well with [Frigate](https://frigate.video), which
records and recognises people, and your automations can react to what Frigate sees.

At the bottom of the menu, switch from **Basic** to **Advanced** first.

## 1. Start the media plane

The media plane is a helper container that fetches the picture from the camera once and passes it on to everybody who
watches. RTSP cameras need it, so start it before you add the first one. You do this once for all cameras.

1. Open **Integrations > Media plane**. The **Overview** tab says that it is not deployed.
2. Set **Network external service** to `host`. This opens port 8189 on your machine, which phones and browsers use for
   the picture.
3. As **LAN host** enter the address of the machine that runs Reeve, for example `192.168.1.20`.
4. Choose **Review deployment**, read what the container may do, and choose **Deploy the media plane**.

If the machine has a firewall, allow port 8189 for UDP and TCP. The port number is fixed.

On Kubernetes, choose `loadBalancer` instead of `host` and enter the address that the load balancer gets.

## 2. Add a camera

1. Find the stream address of your camera. It looks like `rtsp://192.168.1.40:554/stream1`. The manual or a search for
   the model and "RTSP" helps. Some cameras want RTSP switched on in their own app first.
2. Test it with VLC (**Media > Open Network Stream**). Once you see a picture there, you know the address is right.
3. In Reeve, [install the plugin](plugins.md#install-a-plugin) **RTSP Camera** and add an instance. One instance is one
   camera.
4. Enter a **Camera name** and the **RTSP stream URL**. The user name and password go into their own fields, not into
   the address.
5. If the camera can turn, enter its **ONVIF address** too. Otherwise leave it empty.

The camera then appears as a device. Put it [in a room](devices-and-rooms.md#put-a-device-in-a-room-and-name-it) and tap
**Show live**.

> **Note:** Reeve leaves the camera in peace until somebody watches, which saves work for the camera and your Wi-Fi. Online
> therefore means that the camera is set up. To hear about one that has failed, add its address to the tool that monitors
> your network.

## 3. React to what a camera sees

If you run Frigate, Reeve can use what it recognises: people, cars, number plates, sounds and motion.

1. Add the camera to Reeve as above.
2. Install the plugin **Frigate detections** and add an instance for each camera.
3. As **Camera in Reeve** enter the id of the camera. Open the camera in Reeve and copy the last part of the address in
   the browser.
4. Enter the address of the MQTT broker that Frigate uses, and the name of the camera in Frigate's configuration.
5. Switch on **Also report sounds** or **Report motion** if you want them.

An [automation](automations.md) can then start with a trigger such as **Camera — object detected**. For example, Frigate
sees a person at the front door after dark, and the light comes on. The recordings stay in Frigate, where you watch
them.

## If the picture stays dark

| What you see | What to check |
|---|---|
| The tile is dark, the plugin is healthy | Does the stream address work in VLC? Is the media plane running? |
| The picture works at home, not on the road | Reach Reeve through a [VPN](remote-access.md#away-from-home). That is the simplest way |
| It works, but with a long delay | The browser cannot use port 8189. Check the firewall and **LAN host** |
| No controls to turn the camera | Is the **ONVIF address** filled in, and does the camera support ONVIF? The picture works either way |

## Next

- [The phone app](phone-app.md), also as a baby monitor
- [People and access](people-and-access.md): who may see which camera
- [The media plane in detail](../operations/media-plane.md), in the technical docs
